// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class OutStatisticsJsonParserTests
{
    [UnitTheory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("[1]")]
    [InlineData("""[{"statisticType":5,"onStatisticField":"objectid","outStatisticFieldName":"n"}]""")]
    [InlineData("""[{"statisticType":"count","onStatisticField":["objectid"],"outStatisticFieldName":"n"}]""")]
    [InlineData("""[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":{"name":"n"}}]""")]
    [InlineData("""[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":""}]""")]
    [InlineData("""[{"statisticType":"count","onStatisticField":"objectid"}]""")]
    [InlineData("""[{"statisticType":"median","onStatisticField":"objectid","outStatisticFieldName":"n"}]""")]
    public void TryParse_InvalidPayload_ReturnsFalse(string json)
    {
        var ok = OutStatisticsJsonParser.TryParse(json, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void TryParse_InvalidJson_UsesCanonicalMessage()
    {
        var ok = OutStatisticsJsonParser.TryParse("not-json", out _, out var error);

        ok.Should().BeFalse();
        error.Should().Be(OutStatisticsJsonParser.InvalidJsonMessage);
    }

    [UnitTest]
    public void TryParse_EmptyArray_RespectsRequireNonEmpty()
    {
        OutStatisticsJsonParser.TryParse("[]", out var empty, out var error).Should().BeTrue(error);
        empty.Should().BeEmpty();

        OutStatisticsJsonParser.TryParse("[]", out _, out var nonEmptyError, requireNonEmpty: true).Should().BeFalse();
        nonEmptyError.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTheory]
    [InlineData("x y")]
    [InlineData("1count")]
    [InlineData("count\"; --")]
    [InlineData("a_name_that_is_exactly_sixty_four_characters_long_for_postgresql")]
    [InlineData("cnt\r\n[ERR] FORGED_ALIAS")]
    public void TryParse_InvalidOutStatisticFieldName_RejectsWithoutEchoing(string alias)
    {
        var json = $$"""[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":{{JsonSerializer.Serialize(alias)}}}]""";

        var ok = OutStatisticsJsonParser.TryParse(json, out _, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("outStatisticFieldName");
        error.Should().NotContain("FORGED_ALIAS");
    }

    [UnitTheory]
    [InlineData("count", StatisticType.Count)]
    [InlineData("SUM", StatisticType.Sum)]
    [InlineData("Min", StatisticType.Min)]
    [InlineData("max", StatisticType.Max)]
    [InlineData("avg", StatisticType.Avg)]
    [InlineData("stddev", StatisticType.Stddev)]
    [InlineData("VAR", StatisticType.Var)]
    public void TryParse_SupportedStatisticTypes_ParsesCaseInsensitively(string type, StatisticType expected)
    {
        var json = $$"""[{"statisticType":"{{type}}","onStatisticField":"pop","outStatisticFieldName":"件数"}]""";

        var ok = OutStatisticsJsonParser.TryParse(json, out var defs, out var error);

        ok.Should().BeTrue(error);
        defs.Should().ContainSingle();
        defs[0].StatisticType.Should().Be(expected);
        defs[0].OnStatisticField.Should().Be("pop");
        defs[0].OutStatisticFieldName.Should().Be("件数");
    }

    [UnitTest]
    public void TryParse_CustomFieldValidators_AreApplied()
    {
        const string badOnField = """[{"statisticType":"count","onStatisticField":"a-b","outStatisticFieldName":"cnt"}]""";
        OutStatisticsJsonParser.TryParse(
            badOnField, out _, out _, validateOnStatisticField: static f => !f.Contains('-'))
            .Should().BeFalse();

        const string badOutField = """[{"statisticType":"count","onStatisticField":"pop","outStatisticFieldName":"件数"}]""";
        OutStatisticsJsonParser.TryParse(
            badOutField, out _, out var error, validateOutStatisticFieldName: static f => f.All(char.IsAscii))
            .Should().BeFalse();
        error.Should().Contain("outStatisticFieldName");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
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
    public void Parse_InvalidPayload_ReturnsFalse(string json)
    {
        var parsed = OutStatisticsJsonParser.Parse(json);

        parsed.Succeeded.Should().BeFalse();
        parsed.Error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void Parse_InvalidJson_UsesCanonicalMessage()
    {
        var parsed = OutStatisticsJsonParser.Parse("not-json");

        parsed.Succeeded.Should().BeFalse();
        parsed.Error.Should().Be(OutStatisticsJsonParser.InvalidJsonMessage);
    }

    [UnitTest]
    public void Parse_EmptyArray_SucceedsWithNoDefinitions()
    {
        var parsed = OutStatisticsJsonParser.Parse("[]");

        parsed.Succeeded.Should().BeTrue(parsed.Error);
        parsed.Definitions.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("x y")]
    [InlineData("1count")]
    [InlineData("count\"; --")]
    [InlineData("a_name_that_is_exactly_sixty_four_characters_long_for_postgresql")]
    [InlineData("cnt\r\n[ERR] FORGED_ALIAS")]
    public void Parse_InvalidOutStatisticFieldName_RejectsWithoutEchoing(string alias)
    {
        var json = $$"""[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":{{JsonSerializer.Serialize(alias)}}}]""";

        var parsed = OutStatisticsJsonParser.Parse(json);

        parsed.Succeeded.Should().BeFalse();
        parsed.Error.Should().Contain("outStatisticFieldName");
        parsed.Error.Should().NotContain("FORGED_ALIAS");
    }

    [UnitTheory]
    [InlineData("count", StatisticType.Count)]
    [InlineData("SUM", StatisticType.Sum)]
    [InlineData("Min", StatisticType.Min)]
    [InlineData("max", StatisticType.Max)]
    [InlineData("avg", StatisticType.Avg)]
    [InlineData("stddev", StatisticType.Stddev)]
    [InlineData("VAR", StatisticType.Var)]
    public void Parse_SupportedStatisticTypes_ParsesCaseInsensitively(string type, StatisticType expected)
    {
        var json = $$"""[{"statisticType":"{{type}}","onStatisticField":"pop","outStatisticFieldName":"件数"}]""";

        var parsed = OutStatisticsJsonParser.Parse(json);

        parsed.Succeeded.Should().BeTrue(parsed.Error);
        var defs = parsed.Definitions;
        defs.Should().ContainSingle();
        defs[0].StatisticType.Should().Be(expected);
        defs[0].OnStatisticField.Should().Be("pop");
        defs[0].OutStatisticFieldName.Should().Be("件数");
    }

    [UnitTheory]
    [InlineData("a-b", "cnt")]
    [InlineData("pop", "件数")]
    public void Parse_DisallowedFieldName_ReturnsError(string onField, string alias)
    {
        var json = $$"""[{"statisticType":"count","onStatisticField":"{{onField}}","outStatisticFieldName":"{{alias}}"}]""";

        var parsed = OutStatisticsJsonParser.Parse(json, static name => name.All(char.IsAsciiLetter));

        parsed.Succeeded.Should().BeFalse();
        parsed.Error.Should().Be("Each outStatistics field name must be a valid identifier.");
    }

    [UnitTest]
    public void Parse_OverMaxOutStatisticsEntries_ReturnsError()
    {
        var count = OutStatisticsJsonParser.MaxOutStatistics + 1;
        var entries = Enumerable.Range(0, count)
            .Select(i => $$"""{"statisticType":"count","onStatisticField":"*","outStatisticFieldName":"a{{i}}"}""");
        var json = "[" + string.Join(',', entries) + "]";

        var parsed = OutStatisticsJsonParser.Parse(json);

        parsed.Succeeded.Should().BeFalse();
        parsed.Error.Should().Contain(OutStatisticsJsonParser.MaxOutStatistics.ToString(CultureInfo.InvariantCulture));
    }

    [UnitTheory]
    [InlineData("n", "n")]
    [InlineData("n", "N")]
    public void Parse_DuplicateOutStatisticFieldNames_ReturnsErrorNamingDuplicateField(string firstAlias, string secondAlias)
    {
        var json = $$"""
            [
              {"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"{{firstAlias}}"},
              {"statisticType":"sum","onStatisticField":"pop","outStatisticFieldName":"{{secondAlias}}"}
            ]
            """;

        var parsed = OutStatisticsJsonParser.Parse(json);

        parsed.Succeeded.Should().BeFalse();
        parsed.Error.Should().Contain(secondAlias);
        parsed.Error.Should().ContainEquivalentOf("duplicate");
    }
}

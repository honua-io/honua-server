// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Server.Features.Protocols.SpatialAnalytics;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.SpatialAnalytics;

[Protocol(TestProtocols.SpatialAnalytics)]
public sealed class SpatialAnalyticsOutStatisticsTests
{
    [UnitTheory]
    [InlineData("a_name_that_is_exactly_sixty_four_characters_long_for_postgresql")]
    [InlineData("cnt\r\n[ERR] FORGED_SA_ALIAS")]
    public void TryParseOutStatisticsJson_InvalidOrOverlongOutStatisticFieldName_Rejects(string alias)
    {
        var json = $$"""[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":{{JsonSerializer.Serialize(alias)}}}]""";

        var accepted = SpatialAnalyticsRequestHandlers.TryParseOutStatisticsJson(json, out _, out var error);

        accepted.Should().BeFalse();
        error.Should().Contain("outStatisticFieldName");
        error.Should().NotContain("FORGED_SA_ALIAS");
    }

    [UnitTest]
    public void TryParseOutStatisticsJson_NonAsciiOutStatisticFieldName_StillRejects()
    {
        const string json = """[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"件数"}]""";

        var accepted = SpatialAnalyticsRequestHandlers.TryParseOutStatisticsJson(json, out _, out _);

        accepted.Should().BeFalse();
    }

    [UnitTest]
    public void TryParseOutStatisticsJson_ValidAsciiAtIdentifierLimit_IsAccepted()
    {
        var alias = "_" + new string('a', 62);
        var json = $$"""[{"statisticType":"avg","onStatisticField":"score","outStatisticFieldName":"{{alias}}"}]""";

        var accepted = SpatialAnalyticsRequestHandlers.TryParseOutStatisticsJson(json, out var stats, out var error);

        accepted.Should().BeTrue(error);
        stats.Should().ContainSingle();
        stats[0].StatisticType.Should().Be(StatisticType.Avg);
        stats[0].OnStatisticField.Should().Be("score");
        stats[0].OutStatisticFieldName.Should().Be(alias);
    }

    [UnitTest]
    public void TryParseOutStatisticsJson_EmptyArray_IsAccepted()
    {
        var accepted = SpatialAnalyticsRequestHandlers.TryParseOutStatisticsJson("[]", out var stats, out var error);

        accepted.Should().BeTrue(error);
        stats.Should().BeEmpty();
    }
}

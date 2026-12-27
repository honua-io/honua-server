// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerOutStatisticsTests
{
    [UnitTheory]
    [InlineData("x y")]
    [InlineData("1count")]
    [InlineData("count\"; --")]
    [InlineData("a_name_that_is_exactly_sixty_four_characters_long_for_postgresql")]
    [InlineData("cnt\r\n[ERR] FORGED_STAT")]
    public void TryParseOutStatistics_InvalidOutStatisticFieldName_Rejects(string alias)
    {
        var json = $$"""[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":{{JsonSerializer.Serialize(alias)}}}]""";

        var accepted = FeatureServerEndpoints.TryParseOutStatistics(json, out _, out var error);

        accepted.Should().BeFalse();
        error.Should().Contain("outStatisticFieldName");
        error.Should().NotContain("FORGED_STAT");
    }

    [UnitTheory]
    [InlineData("件数")]
    [InlineData("länge_count")]
    [InlineData("\U00020BB7_count")]
    public void TryParseOutStatistics_UnicodeOutStatisticFieldName_IsAccepted(string alias)
    {
        var json = $$"""[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":{{JsonSerializer.Serialize(alias)}}}]""";

        var accepted = FeatureServerEndpoints.TryParseOutStatistics(json, out var stats, out var error);

        accepted.Should().BeTrue(error);
        stats.Should().ContainSingle();
        stats[0].StatisticType.Should().Be(StatisticType.Count);
        stats[0].OutStatisticFieldName.Should().Be(alias);
    }

    [UnitTest]
    public void TryParseOutStatistics_AliasAtPostgreSqlIdentifierLimit_IsAccepted()
    {
        var alias = "_" + new string('a', 62);
        var json = $$"""[{"statisticType":"sum","onStatisticField":"pop","outStatisticFieldName":"{{alias}}"}]""";

        var accepted = FeatureServerEndpoints.TryParseOutStatistics(json, out var stats, out var error);

        accepted.Should().BeTrue(error);
        stats.Should().ContainSingle();
        stats[0].OutStatisticFieldName.Should().Be(alias);
    }

    [UnitTest]
    public void TryParseOutStatistics_EmptyArray_IsAccepted()
    {
        var accepted = FeatureServerEndpoints.TryParseOutStatistics("[]", out var stats, out var error);

        accepted.Should().BeTrue(error);
        stats.Should().BeEmpty();
    }

    [UnitTest]
    public void StatisticsOrderBy_RepeatedGroupByFields_ResolvesAliasShadowingAndGroupField()
    {
        var groupBy = Enumerable.Repeat("name", 10_000).Append("zone").ToImmutableArray();
        var stats = new StatisticDefinition[]
        {
            new() { StatisticType = StatisticType.Count, OnStatisticField = "*", OutStatisticFieldName = "Name" }
        }.ToImmutableArray();

        var ok = Honua.Protocols.GeoServices.FeatureServer.Services.GeoServicesStatisticsOrderBy.TryResolve(
            "name DESC, zone ASC", stats, groupBy, out var orderBy, out var error);

        ok.Should().BeTrue(error);
        orderBy.Select(static c => (c.Field, c.Ascending))
            .Should().Equal(("Name", false), ("zone", true));
    }
}

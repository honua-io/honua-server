// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresStorageMappedTableScanTests
{
    [Theory]
    [InlineData(9_999, null)]
    [InlineData(10_000, 9_900L)]
    [InlineData(150_001, 148_501L)]
    [InlineData(1_000_000, 990_000L)]
    public void RowsToSkip_RecentTotal_LeavesOnePercentToCount(long lastTotal, long? expected) =>
        PostgresStorageMappedFeatureReader.RowsToSkip(lastTotal, TimeSpan.Zero).Should().Be(expected);

    [Fact]
    public void RowsToSkip_ExpiredTotal_SkipsNothing()
    {
        var lifetime = PostgresStorageMappedFeatureReader.LastTotalLifetime;

        PostgresStorageMappedFeatureReader.RowsToSkip(10_000, lifetime - TimeSpan.FromMilliseconds(1)).Should().Be(9_900);
        PostgresStorageMappedFeatureReader.RowsToSkip(10_000, lifetime).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"Node Type":"Aggregate","Plans":[{"Node Type":"Index Only Scan","Index Name":"points_pkey"}]}""", "points_pkey")]
    [InlineData("""{"Node Type":"Aggregate","Plans":[{"Node Type":"Seq Scan"}]}""", null)]
    [InlineData("""{"Node Type":"Aggregate","Plans":[{"Node Type":"Gather","Plans":[{"Node Type":"Index Only Scan","Index Name":"p"}]}]}""", null)]
    [InlineData("""{"Node Type":"Aggregate","Plans":[{"Node Type":"Append","Plans":[{"Node Type":"Index Only Scan","Index Name":"p"}]}]}""", null)]
    [InlineData("""{"Node Type":"Result"}""", null)]
    public void SeriallyCountedIndex_OnlyADirectIndexOnlyScan_NamesItsIndex(string plan, string? expected) =>
        PostgresStorageMappedFeatureReader.SeriallyCountedIndex($$"""[{"Plan":{{plan}}}]""").Should().Be(expected);

    [Theory]
    [InlineData("")]
    [InlineData("[{")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[7]")]
    [InlineData("{}")]
    [InlineData("[{}]")]
    [InlineData("""[{"Plan":[]}]""")]
    [InlineData("""[{"Plan":{"Plans":{}}}]""")]
    [InlineData("""[{"Plan":{"Plans":[7]}}]""")]
    [InlineData("""[{"Plan":{"Plans":[{}]}}]""")]
    [InlineData("""[{"Plan":{"Plans":[{"Node Type":7,"Index Name":"p"}]}}]""")]
    [InlineData("""[{"Plan":{"Plans":[{"Node Type":"Index Only Scan"}]}}]""")]
    [InlineData("""[{"Plan":{"Plans":[{"Node Type":"Index Only Scan","Index Name":7}]}}]""")]
    [InlineData("""[{"Plan":{"Plans":[{"Node Type":"Index Only Scan","Index Name":"\ud800"}]}}]""")]
    public void SeriallyCountedIndex_UnexpectedPlanFormat_NamesNoIndex(string plan) =>
        PostgresStorageMappedFeatureReader.SeriallyCountedIndex(plan).Should().BeNull();

    [Fact]
    public void SeriallyCountedIndex_DeepJoin_IsRead()
    {
        const int Joins = 1_000;
        const string Join = """{"Node Type":"Nested Loop","Plans":[""";
        var joins = string.Concat(Enumerable.Repeat(Join, Joins)) + "{}" + string.Concat(Enumerable.Repeat("]}", Joins));
        var plan = """[{"Plan":{"Plans":[{"Node Type":"Index Only Scan","Index Name":"points_pkey","Plans":[""" + joins + "]}]}}]";

        PostgresStorageMappedFeatureReader.SeriallyCountedIndex(plan).Should().Be("points_pkey");
    }
}

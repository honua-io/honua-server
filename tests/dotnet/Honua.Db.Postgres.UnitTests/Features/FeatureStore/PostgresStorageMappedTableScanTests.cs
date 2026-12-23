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
}

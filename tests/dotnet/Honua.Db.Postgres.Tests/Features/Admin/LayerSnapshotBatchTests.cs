// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Admin;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed class LayerSnapshotBatchTests
{
    [Fact]
    public async Task CopySnapshotPages_ReportsEachPageAndStopsOnShortPage()
    {
        var pages = new Queue<PostgreSqlLayerPublishingService.SnapshotPage>(
        [
            new(2, 10u, "(0,1)"),
            new(2, 10u, "(0,2)"),
            new(1, 10u, "(0,3)"),
        ]);
        var reported = new List<(long Done, long Total)>();

        var copied = await PostgreSqlLayerPublishingService.CopySnapshotPagesAsync(
            batchSize: 2,
            (hasCursor, _, _, _) =>
            {
                Assert.Equal(reported.Count > 0, hasCursor);
                return Task.FromResult(pages.Dequeue());
            },
            (done, total, _) =>
            {
                reported.Add((done, total));
                return Task.CompletedTask;
            },
            rowsTotal: 5,
            CancellationToken.None);

        Assert.Equal(5, copied);
        Assert.Equal([(2L, 5L), (4L, 5L), (5L, 5L)], reported);
    }

    [Fact]
    public async Task CopySnapshotPages_FullPageWithoutCursorFails()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgreSqlLayerPublishingService.CopySnapshotPagesAsync(
                2,
                (_, _, _, _) => Task.FromResult(new PostgreSqlLayerPublishingService.SnapshotPage(2, null, null)),
                report: null,
                rowsTotal: 4,
                CancellationToken.None));

        Assert.Contains("cursor", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PageSql_IsABoundedKeysetInsert()
    {
        var sql = PostgreSqlLayerPublishingService.BuildSnapshotPageSql(
            "\"honua\".\"features\"", "\"public\".\"roads\"", "src.\"geom\"", "'{}'::jsonb");

        Assert.Contains("INSERT INTO", sql, StringComparison.Ordinal);
        Assert.Contains("src.tableoid", sql, StringComparison.Ordinal);
        Assert.Contains("src.ctid", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT @batchSize", sql, StringComparison.Ordinal);
        Assert.Contains("MATERIALIZED", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void PlanSnapshotBlockRanges_CoversEveryBlockOnceAndLeavesTheLastRangeOpen()
    {
        var ranges = PostgreSqlLayerPublishingService.PlanSnapshotBlockRanges(
            new PostgreSqlLayerPublishingService.SnapshotSourceSize(Rows: 10_000, Blocks: 95), batchSize: 1_000).ToList();

        ranges.Should().HaveCount(10);
        ranges[0].FirstBlock.Should().Be(0);
        ranges.Zip(ranges.Skip(1)).Should().OnlyContain(pair => pair.First.EndBlock == pair.Second.FirstBlock);
        ranges.Take(9).Should().OnlyContain(range => range.EndBlock - range.FirstBlock == 10);
        ranges[^1].Should().Be(new PostgreSqlLayerPublishingService.SnapshotBlockRange(90, null));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 40)]
    [InlineData(3, 1)]
    public void PlanSnapshotBlockRanges_SmallOrEmptySource_IsOneOpenRange(long rows, long blocks)
    {
        var ranges = PostgreSqlLayerPublishingService.PlanSnapshotBlockRanges(
            new PostgreSqlLayerPublishingService.SnapshotSourceSize(rows, blocks), batchSize: 5_000);

        ranges.Should().Equal(new PostgreSqlLayerPublishingService.SnapshotBlockRange(0, null));
    }

    [Fact]
    public void PlanSnapshotBlockRanges_RowsWiderThanABlock_StepsOneBlockAtATime()
    {
        var ranges = PostgreSqlLayerPublishingService.PlanSnapshotBlockRanges(
            new PostgreSqlLayerPublishingService.SnapshotSourceSize(Rows: 4, Blocks: 400), batchSize: 1).ToList();

        ranges.Should().HaveCount(4);
        ranges.Take(3).Should().OnlyContain(range => range.EndBlock - range.FirstBlock == 100);
    }

    [Fact]
    public async Task CopySnapshotBlockRanges_ReportsRunningTotalsForEveryRange()
    {
        var reported = new List<(long Done, long Total)>();
        var copied = await PostgreSqlLayerPublishingService.CopySnapshotBlockRangesAsync(
            new PostgreSqlLayerPublishingService.SnapshotBlockCopy(
                new PostgreSqlLayerPublishingService.SnapshotSourceSize(Rows: 5, Blocks: 5),
                BatchSize: 2,
                (range, _) => Task.FromResult(range.EndBlock is null ? 1 : 2))
            {
                Report = (done, total, _) =>
                {
                    reported.Add((done, total));
                    return Task.CompletedTask;
                }
            },
            CancellationToken.None);

        copied.Should().Be(5);
        reported.Should().Equal((2L, 5L), (4L, 5L), (5L, 5L));
    }

    [Fact]
    public void BlockRangeSql_BoundsThePageByTupleIdentityWithoutSortingOrLimiting()
    {
        var projection = new PostgreSqlLayerPublishingService.SnapshotProjection("\"honua\".\"features\"", "\"public\".\"roads\"")
        {
            CanonicalGeometry = "src.\"geom\"",
            AttributesExpression = "'{}'::jsonb"
        };

        var bounded = PostgreSqlLayerPublishingService.BuildSnapshotBlockRangeSql(projection, lastRange: false);
        var last = PostgreSqlLayerPublishingService.BuildSnapshotBlockRangeSql(projection, lastRange: true);

        bounded.Should().Contain("src.ctid >= @firstTid::tid AND src.ctid < @endTid::tid");
        last.Should().Contain("src.ctid >= @firstTid::tid").And.NotContain("@endTid");
        foreach (var sql in new[] { bounded, last })
        {
            sql.Should().NotContain("ORDER BY").And.NotContain("LIMIT").And.NotContain(" OR ").And.NotContain("tableoid");
        }
    }

    [Fact]
    public void UnboundedSql_StaysASingleInsertSelect()
    {
        var sql = PostgreSqlLayerPublishingService.BuildUnboundedSnapshotSql(
            "\"honua\".\"features\"", "\"public\".\"roads\"", "src.\"geom\"", "'{}'::jsonb");

        Assert.Contains("INSERT INTO", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ctid", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Options_RejectNegativeThresholdAndEmptyBatch()
    {
        var negative = new LayerPublishingOptions { AsyncPublishRowThreshold = -1 };
        var empty = new LayerPublishingOptions { MaterializationBatchSize = 0 };

        Assert.False(LayerPublishingOptions.IsValidAsyncPublishRowThreshold(negative.AsyncPublishRowThreshold));
        Assert.False(LayerPublishingOptions.IsValidMaterializationBatchSize(empty.MaterializationBatchSize));
        Assert.Throws<ArgumentOutOfRangeException>(() => negative.GetValidatedAsyncPublishRowThreshold());
        Assert.Throws<ArgumentOutOfRangeException>(() => empty.GetValidatedMaterializationBatchSize());
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.DuckDB.Tests;

public partial class DuckDBFeatureStoreIntegrationTests
{
    private static readonly DateTimeOffset MondayFirstOfJanuary2024 = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task QueryStatisticsAsync_SumOverBigIntColumn_ReturnsInt64()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "id",
                OutStatisticFieldName = "id_total"
            })
        };

        var row = Assert.Single(await _store.QueryStatisticsAsync(LayerId, query));

        Assert.Equal(55L, Assert.IsType<long>(row["id_total"]));
    }

    [Fact]
    public async Task QueryBinsAsync_AutoInterval_ReturnsRequestedBinCountWithDeclaredBoundaries()
    {
        var bin = new BinDefinition { Type = BinType.AutoInterval, Field = "area", NumBins = 5 };

        var rows = await _store.QueryBinsAsync(LayerId, new FeatureQuery(), bin);

        Assert.Equal(5, rows.Length);
        Assert.Equal(100.5, Boundary(rows[0], "lowerBoundary"), precision: 6);
        Assert.Equal(1005.0, Boundary(rows[^1], "upperBoundary"), precision: 6);
        Assert.All(rows, row => Assert.Equal(2L, Convert.ToInt64(row["count"], CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task QueryBinsAsync_QueryLimit_ReturnsTheFirstBins()
    {
        var limited = new FeatureQuery { Limit = 2 };
        var interval = new BinDefinition { Type = BinType.AutoInterval, Field = "area", NumBins = 5 };
        var classes = new BinDefinition { Type = BinType.Classification, Field = "area" };

        var intervalRows = await _store.QueryBinsAsync(LayerId, limited, interval);
        var classRows = await _store.QueryBinsAsync(LayerId, limited, classes);

        Assert.Equal(2, intervalRows.Length);
        Assert.Equal(100.5, Boundary(intervalRows[0], "lowerBoundary"), precision: 6);
        Assert.Equal(2, classRows.Length);
    }

    [Fact]
    public async Task QueryDateBinsAsync_QueryLimit_ReturnsTheFirstBoundary()
    {
        var dateBin = new DateBinDefinition { BinField = "start_time", FixedInterval = TimeSpan.FromDays(7), FixedIntervalOrigin = MondayFirstOfJanuary2024 };

        var row = Assert.Single(await _store.QueryDateBinsAsync(LayerId, new FeatureQuery { Limit = 1 }, dateBin));

        Assert.Equal(MondayFirstOfJanuary2024, AsUtcInstant(row["boundary"]));
    }

    [Fact]
    public async Task QueryBinsAsync_FixedBoundaries_GroupsByBoundaryRanges()
    {
        var bin = new BinDefinition
        {
            Type = BinType.FixedBoundaries,
            Field = "area",
            Boundaries = ImmutableArray.Create(0d, 300d, 1100d)
        };

        var rows = await _store.QueryBinsAsync(LayerId, new FeatureQuery(), bin);

        Assert.Equal(2, rows.Length);
        Assert.Equal((0d, 300d, 2L, 0L), BinSummary(rows[0]));
        Assert.Equal((300d, 1100d, 8L, 1L), BinSummary(rows[1]));
    }

    [Fact]
    public async Task QueryBinsAsync_OpenOuterBins_CountsValuesBeyondTheBoundaries()
    {
        var bin = new BinDefinition
        {
            Type = BinType.FixedBoundaries,
            Field = "area",
            Boundaries = ImmutableArray.Create(250d, 300d, 350d),
            OuterBinsAreOpen = true
        };

        var rows = await _store.QueryBinsAsync(LayerId, new FeatureQuery(), bin);

        Assert.Equal([2L, 8L], rows.Select(row => Convert.ToInt64(row["count"], CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task QueryBinsAsync_FixedIntervalWithEnd_ExcludesValuesPastEnd()
    {
        var bin = new BinDefinition
        {
            Type = BinType.FixedInterval,
            Field = "area",
            IntervalStart = 0,
            IntervalSize = 500,
            IntervalEnd = 1000
        };

        var rows = await _store.QueryBinsAsync(LayerId, new FeatureQuery(), bin);

        Assert.Equal(2, rows.Length);
        Assert.Equal((0d, 500d), (Boundary(rows[0], "lowerBoundary"), Boundary(rows[0], "upperBoundary")));
        Assert.Equal((500d, 1000d), (Boundary(rows[1], "lowerBoundary"), Boundary(rows[1], "upperBoundary")));
        Assert.Equal([4L, 5L], rows.Select(row => Convert.ToInt64(row["count"], CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task QueryBinsAsync_Classification_KeysRowsByFieldName()
    {
        var bin = new BinDefinition { Type = BinType.Classification, Field = "type" };

        var rows = await _store.QueryBinsAsync(LayerId, new FeatureQuery(), bin);

        Assert.Equal(["commercial", "residential"], rows.Select(row => (string?)row["type"]));
    }

    [Fact]
    public async Task QueryDateBinsAsync_FixedIntervalWithOrigin_AlignsBinsToOrigin()
    {
        var dateBin = new DateBinDefinition
        {
            BinField = "start_time",
            FixedInterval = TimeSpan.FromDays(7),
            FixedIntervalOrigin = MondayFirstOfJanuary2024
        };

        var rows = await _store.QueryDateBinsAsync(LayerId, new FeatureQuery(), dateBin);

        Assert.Equal(2, rows.Length);
        Assert.Equal(MondayFirstOfJanuary2024, AsUtcInstant(rows[0]["boundary"]));
        Assert.Equal(MondayFirstOfJanuary2024.AddDays(7), AsUtcInstant(rows[1]["boundary"]));
        Assert.Equal([7L, 3L], rows.Select(row => Convert.ToInt64(row["count"], CultureInfo.InvariantCulture)));
    }

    private static double Boundary(IReadOnlyDictionary<string, object?> row, string column)
        => Convert.ToDouble(row[column], CultureInfo.InvariantCulture);

    private static (double Lower, double Upper, long Count, long BinIndex) BinSummary(IReadOnlyDictionary<string, object?> row)
        => (Boundary(row, "lowerBoundary"),
            Boundary(row, "upperBoundary"),
            Convert.ToInt64(row["count"], CultureInfo.InvariantCulture),
            Convert.ToInt64(row["bin_idx"], CultureInfo.InvariantCulture));

    private static DateTimeOffset AsUtcInstant(object? value) => value switch
    {
        DateTimeOffset instant => instant.ToUniversalTime(),
        DateTime wallClock => new DateTimeOffset(DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified), TimeSpan.Zero),
        _ => throw new InvalidOperationException($"Unexpected boundary value {value}.")
    };
}

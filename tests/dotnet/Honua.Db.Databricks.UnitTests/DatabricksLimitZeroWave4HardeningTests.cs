// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Databricks.Features.FeatureStore;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;
using Honua.TestKit.Attributes;

namespace Honua.Db.Databricks.Tests;

[Trait("Tier", "Fast")]
public sealed class DatabricksLimitZeroWave4HardeningTests
{
    private const int TestLayerId = 1;

    private static (DatabricksFeatureStore Store, CountingDataAccess DataAccess) CreateStore(long totalRows)
    {
        var registry = new DatabricksLayerMappingRegistry([
            new DatabricksLayerMapping
            {
                LayerId = TestLayerId,
                Table = "parcels",
                Catalog = "main",
                Schema = "default",
                GeometryColumn = "geom",
                PrimaryKeyColumn = "id",
                Srid = 4326,
                GeometryType = GeometryType.Point,
                AttributeColumns = ["name"],
            }
        ]);
        var dataAccess = new CountingDataAccess(totalRows);
        var store = new DatabricksFeatureStore(
            registry,
            dataAccess,
            new LayerReadSecurityResolver(null, null, null, null));
        return (store, dataAccess);
    }

    [UnitTest]
    public async Task QueryAsync_LimitZeroWithMatchingRows_ShortCircuitsAndReportsHasMore()
    {
        var (store, dataAccess) = CreateStore(totalRows: 5);

        var result = await store.QueryAsync(TestLayerId, new FeatureQuery { Limit = 0, Offset = 0 });

        Assert.Equal(5, result.TotalCount);
        Assert.Empty(result.Items);
        Assert.True(result.HasMoreResults);
        Assert.Equal(0, dataAccess.SelectCalls);
        Assert.Equal(1, dataAccess.CountCalls);
    }

    [UnitTest]
    public async Task QueryAsync_LimitZeroAtEndOffset_ReportsNoMoreRows()
    {
        var (store, dataAccess) = CreateStore(totalRows: 5);

        var result = await store.QueryAsync(TestLayerId, new FeatureQuery { Limit = 0, Offset = 5 });

        Assert.Equal(5, result.TotalCount);
        Assert.Empty(result.Items);
        Assert.False(result.HasMoreResults);
        Assert.Equal(0, dataAccess.SelectCalls);
        Assert.Equal(1, dataAccess.CountCalls);
    }

    [UnitTest]
    public async Task QueryAsync_NegativeLimit_ShortCircuitsToCountAndReportsHasMore()
    {
        var (store, dataAccess) = CreateStore(totalRows: 3);

        var result = await store.QueryAsync(TestLayerId, new FeatureQuery { Limit = -1, Offset = 0 });

        Assert.Equal(3, result.TotalCount);
        Assert.Empty(result.Items);
        Assert.True(result.HasMoreResults);
        Assert.Equal(0, dataAccess.SelectCalls);
        Assert.Equal(1, dataAccess.CountCalls);
    }

    private sealed class CountingDataAccess(long totalRows) : IDatabricksFeatureDataAccess
    {
        public int SelectCalls { get; private set; }
        public int CountCalls { get; private set; }

        public Task<ImmutableArray<Feature>> ExecuteSelectAsync(DatabricksLayerQuery request, CancellationToken cancellationToken)
        {
            SelectCalls++;
            return Task.FromResult(ImmutableArray<Feature>.Empty);
        }

        public Task<long> ExecuteCountAsync(DatabricksSqlStatement statement, CancellationToken cancellationToken, DataConnection? dataConnection = null)
        {
            CountCalls++;
            return Task.FromResult(totalRows);
        }

        public Task<FeatureExtent?> ExecuteExtentAsync(DatabricksLayerQuery request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<ImmutableArray<long>> ExecuteObjectIdsAsync(DatabricksSqlStatement statement, CancellationToken cancellationToken, DataConnection? dataConnection = null)
            => throw new NotSupportedException();
        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsAsync(DatabricksSqlStatement statement, CancellationToken cancellationToken, DataConnection? dataConnection = null)
            => throw new NotSupportedException();
    }
}

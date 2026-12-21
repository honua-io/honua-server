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
public sealed class DatabricksFeatureStoreOffsetTests
{
    private const int TestLayerId = 1;

    private static DatabricksFeatureStore CreateStore(ImmutableArray<Feature> features)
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
        return new DatabricksFeatureStore(
            registry,
            new StubDataAccess(features),
            new LayerReadSecurityResolver(null, null, null, null));
    }

    [UnitTest]
    public async Task QueryAsync_NegativeOffsetWithPartialPage_ClampsOffsetToZero()
    {
        var features = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty));
        var store = CreateStore(features);

        var result = await store.QueryAsync(TestLayerId, new FeatureQuery { Offset = -5, Limit = 10 });

        Assert.Equal(2, result.TotalCount);
    }

    private sealed class StubDataAccess(ImmutableArray<Feature> features) : IDatabricksFeatureDataAccess
    {
        public Task<ImmutableArray<Feature>> ExecuteSelectAsync(DatabricksLayerQuery request, CancellationToken cancellationToken)
            => Task.FromResult(features);
        public Task<long> ExecuteCountAsync(DatabricksSqlStatement statement, CancellationToken cancellationToken, DataConnection? dataConnection = null)
            => Task.FromResult((long)features.Length);
        public Task<FeatureExtent?> ExecuteExtentAsync(DatabricksLayerQuery request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<ImmutableArray<long>> ExecuteObjectIdsAsync(DatabricksSqlStatement statement, CancellationToken cancellationToken, DataConnection? dataConnection = null)
            => throw new NotSupportedException();
        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsAsync(DatabricksSqlStatement statement, CancellationToken cancellationToken, DataConnection? dataConnection = null)
            => throw new NotSupportedException();
    }
}

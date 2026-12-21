// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.DuckDB.Features.FeatureStore;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.DuckDB.Tests;

[Trait("Tier", "Fast")]
public sealed class DuckDBProviderBoundsTests
{
    private const int TestLayerId = 1;

    private static DuckDBLayerRegistry CreateRegistry()
        => new([
            new DuckDBLayerMapping
            {
                LayerId = TestLayerId,
                TableName = "parcels",
                GeometryColumn = "geom",
                ObjectIdColumn = "id",
                Srid = 4326,
                AttributeColumns = ["name"],
            }
        ]);

    [UnitTheory]
    [InlineData(-1)]
    [InlineData(0)]
    public void NormalizeBatchSize_NonPositive_UsesDefaultBatchSize(int batchSize)
    {
        Assert.Equal(1000, DuckDBFeatureStore.NormalizeBatchSize(batchSize));
    }

    [UnitTest]
    public async Task GetExtentAsync_NullMaxX_ReturnsNullInsteadOfThrowing()
    {
        var provider = new ScriptedConnectionProvider(new ScriptedDbConnection([[1.0, 2.0, DBNull.Value, 4.0]]));
        var dataAccess = new DuckDBFeatureDataAccess(provider, CreateRegistry(), null, NullLogger<DuckDBFeatureDataAccess>.Instance);

        var extent = await dataAccess.GetExtentAsync(TestLayerId, new ParameterizedQuery("SELECT 1", []), new FeatureQuery(), CancellationToken.None);

        Assert.Null(extent);
    }

    [UnitTest]
    public async Task ExecuteSelectProjectedPointsAsync_NullCoordinate_SkipsNullRow()
    {
        var provider = new ScriptedConnectionProvider(new ScriptedDbConnection([[1.0, DBNull.Value], [3.0, 4.0]]));
        var dataAccess = new DuckDBFeatureDataAccess(provider, CreateRegistry(), null, NullLogger<DuckDBFeatureDataAccess>.Instance);

        var points = await dataAccess.ExecuteSelectProjectedPointsAsync(new ParameterizedQuery("SELECT 1", []), new FeatureQuery(), TestLayerId, CancellationToken.None);

        Assert.Single(points);
        Assert.Equal(3.0, points[0].X);
        Assert.Equal(4.0, points[0].Y);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class FeatureQueryBuilderAnalyticsTests
{
    [Theory]
    [InlineData(DensityBinningMode.HexGrid, "ST_HexagonGrid")]
    [InlineData(DensityBinningMode.SquareGrid, "ST_SquareGrid")]
    public void BuildDensityQuery_ProjectedLayer_GeneratesCellsPerPointInsteadOfFullExtent(
        DensityBinningMode mode, string expectedGridFunction)
    {
        var queryBuilder = CreateQueryBuilder();
        var densityQuery = new DensityQuery
        {
            Mode = mode,
            CellSizeMeters = 10d,
            MaxInputFeatures = 100,
            MaxCells = 100
        };

        var result = queryBuilder.BuildDensityQuery(
            layerId: 1,
            new FeatureQuery { SpatialReferenceSrid = 3857 },
            densityQuery);

        result.Sql.Should().NotContain("ST_Extent(pt)");
        result.Sql.Should().NotContain("bounds.extent");
        result.Sql.Should().Contain($"LATERAL {expectedGridFunction}(");
        result.Sql.Should().Contain("ST_SetSRID(s.pt, 3857)");
    }

    [Fact]
    public void BuildDensityQuery_GeographicLayer_GeneratesCellsPerPointInsteadOfFullExtent()
    {
        var queryBuilder = CreateQueryBuilder();
        var densityQuery = new DensityQuery
        {
            Mode = DensityBinningMode.SquareGrid,
            CellSizeMeters = 1000d,
            MaxInputFeatures = 100,
            MaxCells = 100
        };

        var result = queryBuilder.BuildDensityQuery(
            layerId: 1,
            new FeatureQuery { SpatialReferenceSrid = 4326 },
            densityQuery);

        result.Sql.Should().NotContain("ST_Extent(pt)");
        result.Sql.Should().NotContain("b.extent");
        result.Sql.Should().Contain("LATERAL ST_SquareGrid(");
        result.Sql.Should().Contain("ST_SetSRID(s.pt, 0)");
    }
}

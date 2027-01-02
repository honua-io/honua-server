// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderProjectedPointTests
{
    [Fact]
    public void BuildProjectedPointQuery_WithRasterGrid_UsesDistinctPointCellsAndLimit()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            OutputSrid = 4326,
            Limit = 10,
            RasterPointGrid = new RasterPointGrid
            {
                OriginX = -180,
                OriginY = 90,
                CellWidth = 1.5,
                CellHeight = 1.5
            }
        };

        var result = queryBuilder.BuildProjectedPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("WITH point_source AS");
        result.Sql.Should().Contain("projected_points AS");
        result.Sql.Should().Contain("SELECT AVG(x)::double precision AS x, AVG(y)::double precision AS y, COUNT(*) AS feature_count FROM snapped_points GROUP BY cell_x, cell_y ORDER BY cell_x, cell_y");
        result.Sql.Should().Contain("FLOOR((x - $2) / $3)::bigint AS cell_x");
        result.Sql.Should().Contain("FLOOR(($4 - y) / $5)::bigint AS cell_y");
        result.Sql.Should().Contain("LIMIT $6");
        result.WhereParameters.Should().Equal(-180d, 1.5d, 90d, 1.5d);
    }

    [Fact]
    public void BuildProjectedPointQuery_WithRasterGrid_SelectsPerCellFeatureCount()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            OutputSrid = 4326,
            Limit = 10,
            RasterPointGrid = new RasterPointGrid
            {
                OriginX = -180,
                OriginY = 90,
                CellWidth = 1.5,
                CellHeight = 1.5
            }
        };

        var result = queryBuilder.BuildProjectedPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("COUNT(*)");
    }

    [Fact]
    public void BuildProjectedPointQuery_WithRasterGridAndWebMercatorOutput_UsesInlineProjectionFormula()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            OutputSrid = 3857,
            Limit = 10,
            RasterPointGrid = new RasterPointGrid
            {
                OriginX = -20037508.342789244,
                OriginY = 20037508.342789244,
                CellWidth = 512d,
                CellHeight = 512d
            }
        };

        var result = queryBuilder.BuildProjectedPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("ST_X(point_geom) * PI() / 180.0 * 6378137");
        result.Sql.Should().Contain("LEAST(GREATEST(ST_Y(point_geom), -85.05112878), 85.05112878)");
        result.Sql.Should().NotContain("ST_Transform(geometry, 3857)");
        result.WhereParameters.Should().Equal(-20037508.342789244d, 512d, 20037508.342789244d, 512d);
    }

    [Fact]
    public void BuildProjectedPointQuery_WithoutRasterGrid_SelectsProjectedCoordinates()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            OutputSrid = 4326
        };

        var result = queryBuilder.BuildProjectedPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("SELECT ST_X(point_geom) AS x, ST_Y(point_geom) AS y FROM point_source ORDER BY objectid");
        result.Sql.Should().NotContain("DISTINCT ON (cell_x, cell_y)");
        result.WhereParameters.Should().BeEmpty();
    }

    [Fact]
    public void BuildProjectedPointQuery_WithEnvelopeIntersects_UsesBboxOnlySpatialFilter()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            OutputSrid = 4326,
            RasterPointGrid = new RasterPointGrid
            {
                OriginX = -180,
                OriginY = 90,
                CellWidth = 1.5,
                CellHeight = 1.5
            },
            SpatialFilter = SpatialFilter.Create(new byte[] { 1, 2, 3 }, SpatialRelationship.EnvelopeIntersects, 4326)
        };

        var result = queryBuilder.BuildProjectedPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("geometry &&");
        result.Sql.Should().NotContain("ST_Intersects");
        result.WhereParameters.Should().HaveCount(5);
        result.WhereParameters[0].Should().Be(-180d);
        result.WhereParameters[1].Should().Be(1.5d);
        result.WhereParameters[2].Should().Be(90d);
        result.WhereParameters[3].Should().Be(1.5d);
        result.WhereParameters[4].Should().BeEquivalentTo(new byte[] { 1, 2, 3 });
    }

    // OFFSET was never emitted for projected-point queries; page 2
    // always returned page 1 (infinite-loop / duplicate-export bug).
    [Fact]
    public void BuildProjectedPointQuery_WithLimitAndOffset_EmitsBothPlaceholders()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            OutputSrid = 4326,
            Limit = 100,
            Offset = 200
        };

        var result = queryBuilder.BuildProjectedPointQuery(layerId: 1, query);

        // No WHERE params so LIMIT is at $2, OFFSET at $3.
        result.Sql.Should().Contain("LIMIT $2");
        result.Sql.Should().Contain("OFFSET $3");
    }

    [Fact]
    public void BuildProjectedPointQuery_WithOffsetOnly_EmitsOffsetWithoutLimit()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            OutputSrid = 4326,
            Offset = 50
        };

        var result = queryBuilder.BuildProjectedPointQuery(layerId: 1, query);

        result.Sql.Should().NotContain("LIMIT");
        result.Sql.Should().Contain("OFFSET $2");
    }

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        return new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
    }
}

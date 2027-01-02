// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderSpatialFilterParameterTests
{
    [Fact]
    public void BuildSelectGeoServicesPointQuery_WithDisplayPointEnvelope_UsesEnvelopeOnlyPredicate()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            GeometryType = MetadataV2GeometryType.Point,
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(
                [1, 2, 3, 4],
                SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true,
                allowEnvelopeOnly: true,
                envelopeMinX: 1,
                envelopeMinY: 2,
                envelopeMaxX: 3,
                envelopeMaxY: 4)
        };

        var result = queryBuilder.BuildSelectGeoServicesPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("geometry &&");
        result.Sql.Should().NotContain("ST_Intersects");
        result.Sql.Should().NotContain("ST_X(geometry) >=");
        result.Sql.Should().NotContain("ST_Y(geometry) >=");
    }

    [Fact]
    public void BuildSelectGeoServicesPointQuery_WithExactPointSimpleEnvelope_UsesExactCoordinatePredicate()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            GeometryType = MetadataV2GeometryType.Point,
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(
                [1, 2, 3, 4],
                SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true,
                envelopeMinX: 1,
                envelopeMinY: 2,
                envelopeMaxX: 3,
                envelopeMaxY: 4)
        };

        var result = queryBuilder.BuildSelectGeoServicesPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("geometry &&");
        result.Sql.Should().Contain("GeometryType(geometry) = 'POINT'");
        result.Sql.Should().Contain("ST_Intersects");
        result.Sql.Should().Contain("ST_X(geometry) >= ");
        result.Sql.Should().Contain("ST_Y(geometry) >= ");
        result.Sql.Should().Contain("ST_X(geometry) <= ");
        result.Sql.Should().Contain("ST_Y(geometry) <= ");
        result.WhereParameters.OfType<double>().Should().Equal(1d, 2d, 3d, 4d);
    }

    [Fact]
    public void BuildSelectGeoServicesPointQuery_WithPointSimpleEnvelopeWithoutBounds_KeepsExactPredicate()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            GeometryType = MetadataV2GeometryType.Point,
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(
                [1, 2, 3, 4],
                SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true)
        };

        var result = queryBuilder.BuildSelectGeoServicesPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("geometry &&");
        result.Sql.Should().Contain("ST_Intersects");
        result.Sql.Should().NotContain("ST_X(geometry) >=");
        result.Sql.Should().NotContain("ST_Y(geometry) >=");
    }

    [Fact]
    public void BuildSelectGeoServicesPointQuery_WithEnvelopeIntersectsAndBounds_UsesEnvelopeOnlyPredicate()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            GeometryType = MetadataV2GeometryType.Point,
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(
                [1, 2, 3, 4],
                SpatialRelationship.EnvelopeIntersects,
                srid: 4326,
                isSimpleEnvelope: true,
                envelopeMinX: 1,
                envelopeMinY: 2,
                envelopeMaxX: 3,
                envelopeMaxY: 4)
        };

        var result = queryBuilder.BuildSelectGeoServicesPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("geometry &&");
        result.Sql.Should().NotContain("ST_Intersects");
        result.Sql.Should().NotContain("ST_X(geometry) >=");
        result.Sql.Should().NotContain("ST_Y(geometry) >=");
    }

    [Fact]
    public void BuildSelectGeoServicesPointQuery_WithNonEnvelopeIntersects_KeepsExactPredicate()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            GeometryType = MetadataV2GeometryType.Point,
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create([1, 2, 3, 4], SpatialRelationship.Intersects, 4326)
        };

        var result = queryBuilder.BuildSelectGeoServicesPointQuery(layerId: 1, query);

        result.Sql.Should().Contain("geometry &&");
        result.Sql.Should().Contain("ST_Intersects");
    }

    [Fact]
    public void BuildExtentQuery_WithSpatialFilter_AddsGeometryParameter()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var geometry = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(geometry, SpatialRelationship.Intersects, 4326)
        };

        var result = queryBuilder.BuildExtentQuery(layerId: 1, query);

        result.WhereParameters.OfType<byte[]>().Should().ContainSingle(value => value.SequenceEqual(geometry));
        result.Sql.Should().Contain("ST_Intersects");
    }

    [Fact]
    public void BuildExtentQuery_ByteaOutputReprojection_EvaluatesGeometryExpressionOnce()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor());
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            OutputSrid = 3857
        };

        var result = queryBuilder.BuildExtentQuery(
            layerId: 1,
            query,
            Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType.Bytea);

        result.Sql.Should().Contain("WITH extent_rows AS MATERIALIZED (");
        result.Sql.Should().Contain("ST_GeomFromEWKB(geometry)");
        result.Sql.Should().Contain("ST_Extent(geom)");
        result.Sql.Should().Contain("MIN(ST_SRID(geom)) FILTER (WHERE NOT ST_IsEmpty(geom))");
        result.Sql.Should().Contain("MAX(ST_SRID(geom)) FILTER (WHERE NOT ST_IsEmpty(geom))");
        result.Sql.Should().Contain("WHERE geom IS NOT NULL");
        result.Sql.Should().NotContain("ST_Extent(ST_");
        result.Sql.Should().NotContain("ST_SRID(ST_");
        result.Sql.Should().NotContain("ST_IsEmpty(ST_");
        CountOccurrences(result.Sql, " AS geom").Should().Be(1);
    }

    private static int CountOccurrences(string value, string fragment)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(fragment, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += fragment.Length;
        }

        return count;
    }

    [Fact]
    public void BuildMvtTileQuery_WithDistanceFilter_AddsGeometryAndDistanceParameters()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var geometry = new byte[] { 5, 6, 7, 8 };
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.CreateDistanceFilter(
                geometry,
                distance: 5,
                unit: DistanceUnit.Miles,
                withinDistance: true,
                srid: 4326)
        };

        var tileOptions = new TileOptions
        {
            SimplifyZoom = 0,
            TileBuffer = 0,
            TileExtent = 4096
        };

        var tileLimits = new TileLimits
        {
            MaxFeaturesPerTile = 0
        };

        var result = queryBuilder.BuildMvtTileQuery(
            layerId: 1,
            x: 0,
            y: 0,
            z: 5,
            query: query,
            tileOptions: tileOptions,
            tileLimits: tileLimits);

        var distanceInMeters = geometryProcessor.ConvertDistanceToMeters(5, DistanceUnit.Miles);

        // The WithinDistance predicate emits an && envelope pre-filter alongside the exact
        // ST_DWithin geography check, so the filter geometry is bound twice — once for
        // the stored-CRS geometry and once for the geography operand the envelope is derived from.
        result.WhereParameters.OfType<byte[]>()
            .Where(value => value.SequenceEqual(geometry)).Should().HaveCount(2);
        result.WhereParameters.Should().Contain(distanceInMeters);
        result.Sql.Should().Contain("ST_DWithin");
        result.Sql.Should().Contain("&& (SELECT ");
    }

    [Fact]
    public void BuildSelectQuery_WithinDistanceGeographicStorage_EmitsEnvelopePrefilterAndExactGeography()
    {
        // The geodesic ST_DWithin(...::geography) predicate is not GiST-index-usable and
        // forces a full scan. It must be paired with an && envelope pre-filter in the stored CRS.
        // For WGS 84 storage the envelope is the geodesic neighbourhood box, widened by
        // cos(reach latitude) east/west and probed again across the antimeridian. Membership is
        // proven in FeatureQueryBuilderDistancePrefilterIntegrationTests.
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.CreateDistanceFilter(
                [1, 2, 3, 4],
                distance: 1000,
                unit: DistanceUnit.Meters,
                withinDistance: true,
                srid: 4326)
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("geometry && (SELECT ");
        result.Sql.Should().Contain("ST_Segmentize(");
        result.Sql.Should().Contain("cos(radians(");
        result.Sql.Should().Contain("ST_Translate(");
        result.Sql.Should().Contain("ST_DWithin(");
        result.Sql.Should().Contain("::geography");
    }

    [Fact]
    public void BuildSelectQuery_WithinDistanceProjectedStorage_TransformsTheGeodesicBoxAndReprojectsExactCheck()
    {
        // A metre expansion in projected units under-covers wherever the projection scales
        // distance (Web Mercator doubles it at latitude 60). Projected storage instead probes the
        // geodesic neighbourhood box transformed into the stored CRS, falling back to an
        // admit-everything envelope where the box cannot be transformed safely, while the exact
        // geography predicate still reprojects the column to WGS84 (ST_Transform(...,4326)::geography).
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 3857,
            SpatialFilter = SpatialFilter.CreateDistanceFilter(
                [1, 2, 3, 4],
                distance: 1000,
                unit: DistanceUnit.Meters,
                withinDistance: true,
                srid: 3857)
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("geometry && (SELECT ");
        result.Sql.Should().Contain("ST_Envelope(ST_Transform(ST_Segmentize(");
        result.Sql.Should().Contain("ST_MakeEnvelope(");
        result.Sql.Should().NotContain("ST_Translate(");
        result.Sql.Should().Contain("ST_DWithin(");
        result.Sql.Should().Contain("ST_Transform(");
        result.Sql.Should().Contain("::geography");
    }

    [Fact]
    public void BuildSelectQuery_WithinDistanceFootStorage_TransformsTheGeodesicBoxIntoTheFootCrs()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor());

        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 2264,
            SpatialFilter = SpatialFilter.CreateDistanceFilter(
                [1, 2, 3, 4],
                distance: 1000,
                unit: DistanceUnit.Meters,
                withinDistance: true,
                srid: 2264)
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        // The transform into the stored CRS carries its unit (ftUS here), so no separate unit
        // factor is applied; membership is proven in FeatureQueryBuilderDistancePrefilterIntegrationTests.
        result.Sql.Should().Contain("ST_Envelope(ST_Transform(ST_Segmentize(");
        result.Sql.Should().Contain("ST_Transform(ST_SetSRID(ST_GeomFromEWKB(");
    }

    [Fact]
    public void BuildSelectQuery_AntimeridianSplit_ProbesEachHalf()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor());

        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(
                [1, 2, 3, 4],
                SpatialRelationship.Intersects,
                srid: 4326) with
            {
                AntimeridianSplit = true
            }
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("ST_GeometryN(");
        result.Sql.Should().Contain("ST_Intersects(");
    }

    [Fact]
    public void BuildSelectQuery_CrossDatumFilter_UsesCatalogPipeline()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor());

        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilterDatumTransformation = new DatumTransformationSelection
            {
                Name = "NAD_1927_To_NAD_1983_NADCON",
                FromSrid = 4267,
                ToSrid = 4326,
                ProjPipeline = "+proj=pipeline +step +proj=hgridshift +grids=us_noaa_conus.tif",
                TransformForward = true
            },
            SpatialFilter = SpatialFilter.Create(
                [1, 2, 3, 4],
                SpatialRelationship.Intersects,
                srid: 4267)
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("ST_TransformPipeline(");
        result.Sql.Should().Contain("us_noaa_conus.tif");
        result.Sql.Should().NotContain("ST_Transform(ST_GeomFromEWKB(");
    }

    [Fact]
    public void BuildMvtTileQuery_WithCustomGridset_UsesGridsetSridEnvelopeAndTransform()
    {
        // A custom gridset (here British National Grid, SRID 27700) must rasterize the tile
        // in the gridset CRS — ST_MakeEnvelope(..., 27700) and ST_Transform(geom, 27700) — rather
        // than the WebMercator (3857) / WorldCRS84Quad (4326) built-in paths.
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var gridGeometry = new GridGeometry
        {
            Id = "BritishNationalGrid",
            Srid = 27700,
            IsGeographic = false,
            TopLeftX = 0,
            TopLeftY = 1_300_000,
            TileWidth = 256,
            TileHeight = 256,
            Levels =
            [
                new GridLevel(0, ScaleDenominator: 10_000_000, CellSize: 5000, MatrixWidth: 1, MatrixHeight: 1)
            ]
        };

        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var tileOptions = new TileOptions { SimplifyZoom = 0, TileBuffer = 0, TileExtent = 4096 };
        var tileLimits = new TileLimits { MaxFeaturesPerTile = 0 };

        var result = queryBuilder.BuildMvtTileQuery(
            layerId: 1,
            x: 0,
            y: 0,
            z: 0,
            query: query,
            tileOptions: tileOptions,
            tileLimits: tileLimits,
            gridGeometry: gridGeometry);

        result.Sql.Should().Contain("ST_AsMVT");
        result.Sql.Should().Contain("ST_MakeEnvelope");
        result.Sql.Should().Contain("27700");
        result.Sql.Should().Contain("ST_Transform");
        // Built-in tile-envelope helpers must not appear on the custom path.
        result.Sql.Should().NotContain("ST_TileEnvelope");
        result.Sql.Should().NotContain("ST_SnapToGrid");
    }

    [Fact]
    public void BuildMvtTileQuery_WithCustomGridsetOverProjectedLayer_DensifiesFineEnvelopeAndFiltersCoarseInTileCrs()
    {
        var queryBuilder = new FeatureQueryBuilder(
            new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy()),
            new GeometryProcessor());
        var gridGeometry = new GridGeometry
        {
            Id = "CustomWorldMercator",
            Srid = 3857,
            IsGeographic = false,
            TopLeftX = -20_037_508.342789244,
            TopLeftY = 20_037_508.342789244,
            TileWidth = 256,
            TileHeight = 256,
            Levels =
            [
                new GridLevel(0, ScaleDenominator: 559_082_264.0287178, CellSize: 156_543.03392804097, MatrixWidth: 1, MatrixHeight: 1),
                new GridLevel(10, ScaleDenominator: 545_978.7734655447, CellSize: 152.8740565703525, MatrixWidth: 1024, MatrixHeight: 1024)
            ]
        };
        var query = new FeatureQuery { SpatialReferenceSrid = 27700 };
        var tileOptions = new TileOptions { SimplifyZoom = 0, TileBuffer = 0, TileExtent = 4096 };
        var tileLimits = new TileLimits { MaxFeaturesPerTile = 0 };

        var fineResult = queryBuilder.BuildMvtTileQuery(1, 512, 340, 10, query, tileOptions, tileLimits, gridGeometry: gridGeometry);
        fineResult.Sql.Should().Contain("ST_Transform(ST_Segmentize(");

        var coarseResult = queryBuilder.BuildMvtTileQuery(1, 0, 0, 0, query, tileOptions, tileLimits, gridGeometry: gridGeometry);
        coarseResult.Sql.Should().NotContain("ST_Transform(ST_Expand(");
        coarseResult.Sql.Should().NotContain("ST_Transform(ST_Segmentize(");
        coarseResult.Sql.Should().Contain("ST_Intersects(ST_Transform(f.geometry, 3857), ST_Expand(");
    }

    [Fact]
    public void BuildMvtTileQuery_WithNullGridGeometry_KeepsBuiltInWebMercatorPath()
    {
        // Guard the byte-identical built-in path: a null gridGeometry must still emit the
        // ST_TileEnvelope-based WebMercator query (the CITE snapshot guard depends on this).
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery { SpatialReferenceSrid = 3857 };
        var tileOptions = new TileOptions { SimplifyZoom = 0, TileBuffer = 0, TileExtent = 4096 };
        var tileLimits = new TileLimits { MaxFeaturesPerTile = 0 };

        var result = queryBuilder.BuildMvtTileQuery(
            layerId: 1,
            x: 0,
            y: 0,
            z: 5,
            query: query,
            tileOptions: tileOptions,
            tileLimits: tileLimits,
            gridGeometry: null);

        result.Sql.Should().Contain("ST_TileEnvelope");
        result.Sql.Should().NotContain("ST_SnapToGrid");
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.MaxValue)]
    public void BuildDistanceEnvelopePrefilter_DistanceThatOverflows_IsTheCallersError(double distanceInMeters)
    {
        var act = () => FeatureQueryBuilder.BuildDistanceEnvelopePrefilter(
            "geometry", "ST_SetSRID($1, 4326)", "$1::geography", distanceInMeters, spatialReferenceSrid: 4326);

        act.Should().ThrowExactly<ArgumentException>("a range guard is answered as a server error");
    }

    [Fact]
    public void BuildDistanceEnvelopePrefilter_CapsSegmentizePieceLengthAndWidensReach()
    {
        var sql = FeatureQueryBuilder.BuildDistanceEnvelopePrefilter(
            "geometry",
            "ST_SetSRID($1, 4326)",
            "$1::geography",
            distanceInMeters: 1d,
            spatialReferenceSrid: 4326);

        sql.Should().Contain("ST_Length($1::geography)");
        sql.Should().Contain("ST_Perimeter($1::geography)");
        sql.Should().Contain("/ 4096.0");
        sql.Should().Contain("ST_Segmentize($1::geography, s.seg_len)");
        sql.Should().Contain("g.seg_len / 2.0");
    }
}

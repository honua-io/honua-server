// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed partial class FeatureQueryBuilderAnalyticsTests
{
    [Fact]
    public void BuildBufferAggregateQuery_DissolveTrue_AppliesInputLimitInsideSrcCte()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery { SpatialReferenceSrid = 32610 };
        var bufferQuery = new BufferAggregateQuery
        {
            Distance = 100d,
            Unit = DistanceUnit.Meters,
            Dissolve = true,
            MaxInputFeatures = 5_000
        };

        var result = queryBuilder.BuildBufferAggregateQuery(layerId: 1, query, bufferQuery);

        // LIMIT must live inside the src CTE so ST_Buffer / ST_Union only see the
        // bounded input set. A trailing LIMIT (after the aggregation) is exactly
        // what the review flagged.
        result.Sql.Should().Contain("WITH src AS (");
        result.Sql.Should().Contain("LIMIT $3)");
        // The aggregation must reference the decoded CTE alias rather than a raw
        // `{column}` expression.
        result.Sql.Should().Contain("ST_Union(ST_Buffer(ST_Force2D(geom_m)");
        result.Sql.Should().Contain("FROM src");
        // No stray trailing LIMIT on the outer query — the only parameterised LIMIT
        // must be the one that lives inside the src CTE.
        var sqlText = result.Sql;
        sqlText.LastIndexOf("LIMIT $", StringComparison.Ordinal)
            .Should().Be(sqlText.IndexOf("LIMIT $", StringComparison.Ordinal));
        sqlText.TrimEnd().EndsWith("FROM src").Should().BeTrue();
    }

    [Fact]
    public void BuildBufferAggregateQuery_WithByteaStorage_DecodesGeometryInsideSrcCte()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var bufferQuery = new BufferAggregateQuery
        {
            Distance = 250d,
            Unit = DistanceUnit.Meters,
            Dissolve = true,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildBufferAggregateQuery(
            layerId: 1, query, bufferQuery, GeometryStorageType.Bytea);

        // The decoded operand must appear in the CTE (not a raw `geometry` reference).
        result.Sql.Should().Contain("ST_SetSRID(ST_GeomFromEWKB(geometry), 4326)");
        result.Sql.Should().Contain("AS geom_m");
        // The outer aggregation should reference the decoded metres alias, not raw geometry.
        result.Sql.Should().Contain("ST_Buffer(ST_Force2D(geom_m)");
        result.Sql.Should().NotContain("ST_Buffer(geometry");
        result.Sql.Should().Contain("+proj=aeqd");
        result.Sql.Should().NotContain("3857");
    }

    [Fact]
    public void BuildBufferAggregateQuery_GeographicLayer_BuffersOnAzimuthalPlane()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [0x01],
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.EnvelopeIntersects,
                IsSimpleEnvelope = true,
                EnvelopeMinX = -1,
                EnvelopeMinY = 59.5,
                EnvelopeMaxX = 1,
                EnvelopeMaxY = 60.5
            }
        };
        var bufferQuery = new BufferAggregateQuery
        {
            Distance = 1000d,
            Unit = DistanceUnit.Meters,
            Dissolve = false,
            MaxInputFeatures = 10
        };

        var result = queryBuilder.BuildBufferAggregateQuery(layerId: 1, query, bufferQuery);

        result.Sql.Should().Contain("+proj=aeqd");
        result.Sql.Should().Contain("+lat_0=60");
        result.Sql.Should().Contain("+ellps=WGS84");
        result.Sql.Should().Contain("ST_TransformPipeline(ST_Buffer(ST_Force2D(geom_m)");
        result.Sql.Should().Contain("ST_SetSRID(");
        result.Sql.Should().NotContain("3857");
        result.Sql.Should().Contain("LIMIT $4)");
    }

    [Fact]
    public void BuildBufferAggregateQuery_ProjectedFeetAndUtm_PreservesNativeSridAndScalesDistance()
    {
        var queryBuilder = CreateQueryBuilder();
        var bufferQuery = new BufferAggregateQuery
        {
            Distance = 100d,
            Unit = DistanceUnit.Meters,
            Dissolve = true,
            MaxInputFeatures = 10
        };

        foreach (var srid in new[] { 2227, 32610 })
        {
            var result = queryBuilder.BuildBufferAggregateQuery(
                layerId: 1, new FeatureQuery { SpatialReferenceSrid = srid }, bufferQuery);

            result.Sql.Should().NotContain("+proj=aeqd");
            result.Sql.Should().NotContain("ST_Transform(geometry, 3857)");
            result.Sql.Should().Contain("geometry AS geom_m");
            result.Sql.Should().Contain($"WHERE srid = {srid} LIMIT 1), 1.0))");
            result.Sql.Should().Contain("ST_Transform(ST_Union(ST_Buffer(ST_Force2D(geom_m), ($2 / COALESCE(");
        }
    }

    [Fact]
    public void BuildBufferAggregateQuery_WebMercatorLayer_BuffersGroundMetresOnAzimuthalPlane()
    {
        var queryBuilder = CreateQueryBuilder();
        var bufferQuery = new BufferAggregateQuery
        {
            Distance = 500d,
            Unit = DistanceUnit.Feet,
            Dissolve = false,
            MaxInputFeatures = 10
        };

        var result = queryBuilder.BuildBufferAggregateQuery(
            layerId: 1, new FeatureQuery { SpatialReferenceSrid = 3857 }, bufferQuery);

        result.Sql.Should().Contain("ST_Transform(geometry, 4326) AS geom");
        result.Sql.Should().Contain("+proj=aeqd");
        result.Sql.Should().Contain("ST_Buffer(ST_Force2D(geom_m), $2)");
        result.Sql.Should().NotContain("WHERE srid = 3857");
    }

    [Fact]
    public void BuildClusterQuery_ProjectedUtmAndFeet_PreservesNativeSridAndScalesEps()
    {
        var queryBuilder = CreateQueryBuilder();
        var clusterQuery = new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 250d,
            MinPoints = 2,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = false,
            MaxInputFeatures = 10
        };

        foreach (var srid in new[] { 2227, 32610 })
        {
            var result = queryBuilder.BuildClusterQuery(
                layerId: 1, new FeatureQuery { SpatialReferenceSrid = srid }, clusterQuery);

            result.Sql.Should().NotContain("+proj=aeqd");
            result.Sql.Should().NotContain("ST_Transform(geometry, 3857)");
            result.Sql.Should().Contain($"ST_ClusterDBSCAN(geometry, eps => ($2 / COALESCE(");
            result.Sql.Should().Contain($"WHERE srid = {srid} LIMIT 1), 1.0))");
        }
    }

    [Fact]
    public void BuildDensityQuery_ProjectedUtmAndFeet_StampsNativeSridOnExtentAndScalesCellSize()
    {
        var queryBuilder = CreateQueryBuilder();
        var densityQuery = new DensityQuery
        {
            Mode = DensityBinningMode.HexGrid,
            CellSizeMeters = 500d,
            MaxInputFeatures = 10,
            MaxCells = 10
        };

        foreach (var srid in new[] { 2227, 32610 })
        {
            var result = queryBuilder.BuildDensityQuery(
                layerId: 1, new FeatureQuery { SpatialReferenceSrid = srid }, densityQuery);

            result.Sql.Should().NotContain("+proj=aeqd");
            result.Sql.Should().NotContain("ST_Transform(geometry, 3857)");
            result.Sql.Should().Contain($"ST_SetSRID(ST_Extent(pt)::geometry, {srid})");
            result.Sql.Should().Contain($"ST_HexagonGrid(($2 / COALESCE(");
            result.Sql.Should().Contain($"WHERE srid = {srid} LIMIT 1), 1.0)), bounds.extent::geometry)");
        }
    }

    [Fact]
    public void BuildClusterQuery_NoEnvelope_UsesShortArcAndPlaneTiles()
    {
        var queryBuilder = CreateQueryBuilder();
        var result = queryBuilder.BuildClusterQuery(layerId: 1, new FeatureQuery { SpatialReferenceSrid = 4326 },
            new ClusterQuery
            {
                Algorithm = ClusterAlgorithm.DbScan,
                Eps = 1500d,
                MinPoints = 1,
                DistanceUnit = DistanceUnit.Meters,
                ReturnHullPerCluster = false,
                MaxInputFeatures = 10
            });

        result.Sql.Should().Contain("+proj=aeqd");
        result.Sql.Should().Contain("lead(lon) OVER (ORDER BY lon)");
        result.Sql.Should().Contain("360.0 - f.gap");
        result.Sql.Should().Contain("ST_X(ST_Centroid(e.ext))");
        result.Sql.Should().Contain("PARTITION BY plane_id");
        result.Sql.Should().Contain(AzimuthalGroundPlane.PlaneTileMetres.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        result.Sql.Should().Contain(AzimuthalGroundPlane.SinglePlaneMaxCornerMetres.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        result.Sql.Should().NotContain("3857");
    }

    [Fact]
    public void BuildClusterQuery_DatelineEnvelope_KeepsShortArcCentre()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [0x01],
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.EnvelopeIntersects,
                IsSimpleEnvelope = false,
                AntimeridianSplit = true
            }
        };

        var result = queryBuilder.BuildClusterQuery(layerId: 1, query, new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 1500d,
            MinPoints = 1,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = false,
            MaxInputFeatures = 10
        });

        result.Sql.Should().Contain("lead(lon) OVER (ORDER BY lon)");
        result.Sql.Should().Contain("360.0 - f.gap");
        result.Sql.Should().Contain("center_lon_single");
        result.Sql.Should().Contain("PARTITION BY plane_id");
        result.Sql.Should().NotContain("+lon_0=180");
        AzimuthalGroundPlane.EnvelopeFitsOnePlane(-179, 179, -1, 1).Should().BeFalse();
    }

    [Fact]
    public void BuildClusterQuery_WideEnvelope_SplitsAzimuthalPlanes()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [0x01],
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.EnvelopeIntersects,
                IsSimpleEnvelope = true,
                EnvelopeMinX = -30,
                EnvelopeMinY = 60,
                EnvelopeMaxX = 30,
                EnvelopeMaxY = 60
            }
        };

        var result = queryBuilder.BuildClusterQuery(layerId: 1, query, new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 1000d,
            MinPoints = 1,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = false,
            MaxInputFeatures = 10
        });

        result.Sql.Should().Contain("PARTITION BY plane_id");
        result.Sql.Should().Contain(AzimuthalGroundPlane.PlaneTileMetres.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        result.Sql.Should().Contain("+lat_0=' ||");
        result.Sql.Should().NotContain("+lat_0=60");
        AzimuthalGroundPlane.EnvelopeFitsOnePlane(-30, 30, 60, 60).Should().BeFalse();
    }

    [Fact]
    public void BuildClusterQuery_WideExtent_DbscanOverlapsNeighborTilesByEps()
    {
        // Equatorial longitudes -26.410738 and -26.402738 are about 891 m apart
        // and fall in adjacent 400 km tiles when the extent runs from -30 to 30.
        // eps 1000 must keep that pair connected instead of marking both as noise.
        var metresPerDegreeLon = AzimuthalGroundPlane.MetresPerDegree(0d).MetresPerDegreeLon;
        var west = PlaneIndex(-30d, -26.410738d, metresPerDegreeLon);
        var east = PlaneIndex(-30d, -26.402738d, metresPerDegreeLon);
        east.Should().Be(west + 1);
        (0.008d * metresPerDegreeLon).Should().BeInRange(800d, 1000d);

        var result = BuildWideCluster(ClusterAlgorithm.DbScan, eps: 1000d, k: null);

        result.Sql.Should().Contain("tile_membership");
        result.Sql.Should().Contain("generate_series");
        result.Sql.Should().Contain("ST_DWithin(p.geom_m, n.geom_m, $2)");
        result.Sql.Should().Contain("m2.objectid = m1.objectid");
        result.Sql.Should().Contain("cluster_walk");
        result.Sql.Should().Contain("ST_ClusterDBSCAN(geom_m");
        result.Sql.Should().Contain("PARTITION BY plane_id");
        result.Sql.Should().NotContain("3857");
    }

    [Fact]
    public void BuildClusterQuery_WideExtent_KMeansKeepsGlobalK()
    {
        var result = BuildWideCluster(ClusterAlgorithm.KMeans, eps: null, k: 1);

        result.Sql.Should().Contain("ST_ClusterKMeans(geom_m, $2) OVER (ORDER BY source_ordinal");
        result.Sql.Should().NotContain("ST_ClusterKMeans(geom_m, $2) OVER (PARTITION BY plane_id");
        result.Sql.Should().Contain("center_lon_single");
        result.Sql.Should().Contain("kmeans_input");
        result.Sql.Should().NotContain("tile_membership");
        result.Sql.Should().NotContain("3857");
    }

    [Fact]
    public void ClippedTileCenterLatitude_PartialPolarTile_StaysInsideNinetyDegrees()
    {
        // Latitudes 0 and 89.99 on one meridian. The northern 400 km tile is
        // plane_y 25 and its unclipped centre is about 91.783.
        var (metresPerDegreeLat, _) = AzimuthalGroundPlane.MetresPerDegree(44.995d);
        var northMetres = 89.99d * metresPerDegreeLat;
        var planeY = (int)Math.Floor(northMetres / AzimuthalGroundPlane.PlaneTileMetres);
        var maxPlaneY = Math.Max(
            (int)Math.Ceiling(northMetres / AzimuthalGroundPlane.PlaneTileMetres) - 1,
            0);
        planeY = Math.Min(planeY, maxPlaneY);
        planeY.Should().Be(25);

        var south = planeY * AzimuthalGroundPlane.PlaneTileMetres / metresPerDegreeLat;
        var north = (planeY + 1) * AzimuthalGroundPlane.PlaneTileMetres / metresPerDegreeLat;
        var unclipped = (south + north) / 2d;
        unclipped.Should().BeApproximately(91.783d, 0.01d);
        var clipped = AzimuthalGroundPlane.ClippedTileCenterLatitude(south, north);
        clipped.Should().BeInRange(-90d, 90d);
        clipped.Should().BeLessThan(90d);

        var sql = BuildWideCluster(ClusterAlgorithm.DbScan, eps: 1000d, k: null).Sql;
        sql.Should().Contain("LEAST(GREATEST(");
        sql.Should().Contain("-90.0");
        sql.Should().Contain("90.0");
    }

    [Fact]
    public void BuildDensityQuery_WideExtent_BinsInsideAzimuthalTiles()
    {
        var queryBuilder = CreateQueryBuilder();
        var result = queryBuilder.BuildDensityQuery(layerId: 1, new FeatureQuery { SpatialReferenceSrid = 4326 },
            new DensityQuery
            {
                Mode = DensityBinningMode.SquareGrid,
                CellSizeMeters = 1000d,
                MaxInputFeatures = 10,
                MaxCells = 10
            });

        result.Sql.Should().Contain("+proj=aeqd");
        result.Sql.Should().Contain("ST_TransformPipeline(c.cell,");
        result.Sql.Should().Contain("s.plane_id = c.plane_id");
        result.Sql.Should().Contain(AzimuthalGroundPlane.PlaneTileMetres.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        result.Sql.Should().NotContain("ST_Transform(c.cell, 4326)");
        result.Sql.Should().NotContain("3857");
    }

    [Fact]
    public void AzimuthalScale_AtPlaneLimits_StaysWithinOnePercent()
    {
        // Tangential scale of azimuthal equidistant is rho/sin(rho)
        // on the WGS 84 semi-major axis. Web Mercator at 60°N is sec(latitude) = 2,
        // so a 1,000 m ground separation is 2,000 m in EPSG:3857 and a requested
        // 1,000 m buffer only reaches about 500 m on the ground — below 600 m.
        AzimuthalGroundPlane.TangentialScaleError(AzimuthalGroundPlane.SinglePlaneMaxCornerMetres)
            .Should().BeLessThan(0.01);
        var tileCorner = Math.Sqrt(2d) * AzimuthalGroundPlane.PlaneTileMetres / 2d;
        AzimuthalGroundPlane.TangentialScaleError(tileCorner).Should().BeLessThan(0.001);
        AzimuthalGroundPlane.TangentialScaleError(1_700_000d).Should().BeGreaterThan(0.01);

        var mercatorScaleAt60N = 1d / Math.Cos(60d * Math.PI / 180d);
        mercatorScaleAt60N.Should().BeApproximately(2d, 1e-9);
        (1000d / mercatorScaleAt60N).Should().BeApproximately(500d, 1e-6);
        (1000d / mercatorScaleAt60N).Should().BeLessThan(600d);

        AzimuthalGroundPlane.EnvelopeFitsOnePlane(-0.01, 0.01, 59.99, 60.01).Should().BeTrue();
        AzimuthalGroundPlane.EnvelopeFitsOnePlane(-10, 10, 59, 61).Should().BeTrue();
    }

    [Fact]
    public void BuildClusterQuery_WithByteaStorage_PerFeatureModeUsesTypedGeomInOutput()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var clusterQuery = new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 50d,
            MinPoints = 5,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = false,
            MaxInputFeatures = 10_000
        };

        var result = queryBuilder.BuildClusterQuery(
            layerId: 1, query, clusterQuery, GeometryStorageType.Bytea);

        // The CTE must materialise the decoded geometry under the `geom` alias
        // so the outer SELECT does not call ST_AsGeoJSON on a bytea. The
        // emitted geometry is wrapped in ST_Transform(_, 4326) so the
        // GeoJSON response complies with application/geo+json's WGS 84
        // contract regardless of the layer's stored SRID.
        result.Sql.Should().Contain("ST_SetSRID(ST_GeomFromEWKB(geometry), 4326) AS geom");
        result.Sql.Should().Contain("ST_AsGeoJSON(ST_Transform(geom, 4326)) AS \"geometry\"");
        result.Sql.Should().NotContain("ST_AsGeoJSON(geometry) AS \"geometry\"");
    }

    [Fact]
    public void BuildClusterQuery_WithByteaStorage_HullModeUsesTypedGeomInStCollect()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var clusterQuery = new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 50d,
            MinPoints = 5,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = true,
            MaxInputFeatures = 10_000
        };

        var result = queryBuilder.BuildClusterQuery(
            layerId: 1, query, clusterQuery, GeometryStorageType.Bytea);

        // Hull mode collects the decoded geometry via the `geom` alias — ST_Collect
        // against a raw bytea column would fail at execution time.
        result.Sql.Should().Contain("ST_ConvexHull(ST_Collect(geom))");
        result.Sql.Should().NotContain("ST_Collect(geometry)");
    }

    [Fact]
    public void BuildClusterQuery_HullMode_AppliesMaxClustersLimitAfterGrouping()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var clusterQuery = new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 50d,
            MinPoints = 1,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = true,
            MaxInputFeatures = 10_000,
            MaxClusters = 250
        };

        var result = queryBuilder.BuildClusterQuery(layerId: 1, query, clusterQuery);

        // Hull mode must cap the grouped result set in SQL so Postgres does not
        // sort/materialize arbitrarily many clusters before the handler trims.
        result.Sql.Should().Contain("GROUP BY cluster_id ORDER BY \"featureCount\" DESC LIMIT $5");
        result.WhereParameters.Should().HaveCount(4);
        result.WhereParameters[^1].Should().Be(251);
    }

    [Fact]
    public void BuildClusterQuery_GeographicLayer_UsesAzimuthalEquidistantMeters()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [0x01],
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.EnvelopeIntersects,
                IsSimpleEnvelope = true,
                EnvelopeMinX = -10,
                EnvelopeMinY = 59,
                EnvelopeMaxX = 10,
                EnvelopeMaxY = 61
            }
        };
        var clusterQuery = new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 1000d,
            MinPoints = 1,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = false,
            MaxInputFeatures = 100
        };

        var result = queryBuilder.BuildClusterQuery(layerId: 1, query, clusterQuery);

        result.Sql.Should().Contain("+proj=aeqd");
        result.Sql.Should().Contain("+lat_0=60");
        result.Sql.Should().Contain("+ellps=WGS84");
        result.Sql.Should().NotContain("ST_Transform(geom, 3857)");
        result.Sql.Should().NotContain("ST_Transform(ST_SetSRID");
    }

    [Fact]
    public void BuildDensityQuery_GeographicLayer_ProjectsCellsBackFromAzimuthalPlane()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var densityQuery = new DensityQuery
        {
            Mode = DensityBinningMode.SquareGrid,
            CellSizeMeters = 1000d,
            MaxInputFeatures = 100,
            MaxCells = 10
        };

        var result = queryBuilder.BuildDensityQuery(layerId: 1, query, densityQuery);

        result.Sql.Should().Contain("+proj=aeqd");
        result.Sql.Should().Contain("ST_TransformPipeline(c.cell,");
        result.Sql.Should().NotContain("ST_Transform(c.cell, 4326)");
        result.Sql.Should().NotContain("ST_SetSRID(ST_Extent(pt)::geometry, 3857)");
    }

    [Fact]
    public void BuildClusterQuery_WebMercatorLayer_StaysPlanar()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery { SpatialReferenceSrid = 3857 };
        var clusterQuery = new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 1000d,
            MinPoints = 1,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = false,
            MaxInputFeatures = 100
        };

        var result = queryBuilder.BuildClusterQuery(layerId: 1, query, clusterQuery);

        result.Sql.Should().NotContain("+proj=aeqd");
        result.Sql.Should().NotContain("ST_Transform(geom, 3857)");
        result.Sql.Should().Contain("ST_ClusterDBSCAN(");
    }

    [Fact]
    public void BuildSpatialJoinQuery_WithByteaStorage_UsesDecodedOperandsInPredicateAndOutput()
    {
        var queryBuilder = CreateQueryBuilder();
        var targetQuery = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 7,
            // Same SRID as the target so the same-CRS fast path is exercised.
            // The cross-CRS variant is covered by its own dedicated test.
            JoinLayerSrid = 4326,
            Predicate = SpatialJoinPredicate.Intersects,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildSpatialJoinQuery(
            targetLayerId: 1, targetQuery, joinQuery, GeometryStorageType.Bytea);

        // Target CTE must carry the decoded geometry under `geom` so the outer
        // SELECT / GROUP BY / predicate can use a typed geometry expression. The
        // emitted geometry is wrapped in ST_Transform(_, 4326) so the GeoJSON
        // response complies with application/geo+json's WGS 84 contract.
        result.Sql.Should().Contain("ST_SetSRID(ST_GeomFromEWKB(geometry), 4326) AS geom");
        result.Sql.Should().Contain("ST_AsGeoJSON(ST_Transform(t.geom, 4326)) AS \"geometry\"");
        result.Sql.Should().Contain("GROUP BY t.objectid, t.attributes, t.geom");

        // Predicate must reference `t.geom` and the decoded j-side expression —
        // raw `t.geometry && j.geometry` would fail under bytea storage. Same-CRS
        // joins skip the ST_Transform wrap on the join operand so the GiST-index
        // friendly `&&` fast-path stays intact.
        result.Sql.Should().Contain(
            "t.geom && ST_SetSRID(ST_GeomFromEWKB(j.geometry), 4326) AND " +
            "ST_Intersects(t.geom, ST_SetSRID(ST_GeomFromEWKB(j.geometry), 4326))");
        result.Sql.Should().NotContain("t.geometry && j.geometry");
        result.Sql.Should().NotContain("ST_Transform(ST_SetSRID(ST_GeomFromEWKB(j.geometry)");
    }

    [Fact]
    public void BuildSpatialJoinQuery_WithDWithinByteaStorage_CastsDecodedOperandsToGeography()
    {
        var queryBuilder = CreateQueryBuilder();
        var targetQuery = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 7,
            // Same SRID as the target — keeps the existing assertion shape and
            // exercises the no-cross-CRS fast path. The cross-CRS variant has
            // its own dedicated test below.
            JoinLayerSrid = 4326,
            Predicate = SpatialJoinPredicate.DWithin,
            DistanceMeters = 500d,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildSpatialJoinQuery(
            targetLayerId: 1, targetQuery, joinQuery, GeometryStorageType.Bytea);

        // DWithin now casts the decoded operands to geography, not the raw bytea column.
        result.Sql.Should().Contain(
            "ST_DWithin(ST_Transform(t.geom, 4326)::geography, ST_Transform(ST_SetSRID(ST_GeomFromEWKB(j.geometry), 4326), 4326)::geography");
        result.Sql.Should().NotContain("t.geometry::geography");
    }

    [Theory]
    [InlineData(3857, 3857, "ST_DWithin(ST_Transform(t.geom, 4326)::geography, ST_Transform(j.geometry, 4326)::geography")]
    [InlineData(26910, 4326, "ST_DWithin(ST_Transform(t.geom, 4326)::geography, ST_Transform(j.geometry, 4326)::geography")]
    [InlineData(4326, 26910, "ST_DWithin(ST_Transform(t.geom, 4326)::geography, ST_Transform(j.geometry, 4326)::geography")]
    [InlineData(4326, 4326, "ST_DWithin(ST_Transform(t.geom, 4326)::geography, ST_Transform(j.geometry, 4326)::geography")]
    [InlineData(null, null, "ST_DWithin(t.geom::geography, j.geometry::geography")]
    public void BuildSpatialJoinQuery_WithDWithin_UsesTheIndexedWgs84GeographyForKnownSpatialReferences(
        int? targetSrid,
        int? joinSrid,
        string expectedPredicatePrefix)
    {
        var queryBuilder = CreateQueryBuilder();
        var targetQuery = new FeatureQuery { SpatialReferenceSrid = targetSrid };
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 7,
            JoinLayerSrid = joinSrid,
            Predicate = SpatialJoinPredicate.DWithin,
            DistanceMeters = 500d,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildSpatialJoinQuery(
            targetLayerId: 1, targetQuery, joinQuery, GeometryStorageType.Geometry);

        result.Sql.Should().Contain(expectedPredicatePrefix);
        result.Sql.Should().NotContain("ST_Transform(ST_Transform(");
    }

    [Fact]
    public void BuildSpatialJoinQuery_JoinContainsTarget_PutsTheJoinGeometryFirstInStContains()
    {
        // The canonical member name fixes the operand order, so
        // the point-in-polygon direction must emit ST_Contains(join, target). The
        // reversed form silently matched nothing for a point target layer.
        var queryBuilder = CreateQueryBuilder();
        var targetQuery = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 7,
            JoinLayerSrid = 4326,
            Predicate = SpatialJoinPredicate.JoinContainsTarget,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildSpatialJoinQuery(
            targetLayerId: 1, targetQuery, joinQuery, GeometryStorageType.Geometry);

        result.Sql.Should().Contain("ST_Contains(j.geometry, t.geom)");
        result.Sql.Should().NotContain("ST_Contains(t.geom, j.geometry)");
    }

    [Fact]
    public void BuildSpatialJoinQuery_TargetContainsJoin_PutsTheTargetGeometryFirstInStContains()
    {
        var queryBuilder = CreateQueryBuilder();
        var targetQuery = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 7,
            JoinLayerSrid = 4326,
            Predicate = SpatialJoinPredicate.TargetContainsJoin,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildSpatialJoinQuery(
            targetLayerId: 1, targetQuery, joinQuery, GeometryStorageType.Geometry);

        result.Sql.Should().Contain("ST_Contains(t.geom, j.geometry)");
        result.Sql.Should().NotContain("ST_Contains(j.geometry, t.geom)");
    }

    [Fact]
    public void BuildSpatialJoinQuery_WithCrossCrsJoinLayer_ReprojectsEachJoinGeometryOnce()
    {
        var queryBuilder = CreateQueryBuilder();
        var targetQuery = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 7,
            JoinLayerSrid = 3857,
            Predicate = SpatialJoinPredicate.Intersects,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildSpatialJoinQuery(
            targetLayerId: 1, targetQuery, joinQuery, GeometryStorageType.Geometry);

        result.Sql.Should().Contain("join_src AS MATERIALIZED (SELECT objectid, attributes, ST_Transform(j.geometry, 4326) AS geometry");
        result.Sql.Should().Contain("LEFT JOIN join_src j ON t.geom && j.geometry AND ST_Intersects(t.geom, j.geometry)");
        result.Sql.Split("ST_Transform(j.geometry").Should().HaveCount(2, "the join geometry is reprojected in one place");
    }

    [Fact]
    public void BuildSpatialJoinQuery_WithSameCrsJoinLayer_DoesNotWrapJoinOperand()
    {
        var queryBuilder = CreateQueryBuilder();
        var targetQuery = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 7,
            JoinLayerSrid = 4326,
            Predicate = SpatialJoinPredicate.Intersects,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildSpatialJoinQuery(
            targetLayerId: 1, targetQuery, joinQuery, GeometryStorageType.Geometry);

        // Same-CRS joins must not wrap the join operand with ST_Transform —
        // doing so would discard the GiST index on j.geometry. The fast path
        // keeps the raw `j.geometry` operand under Geometry storage.
        result.Sql.Should().Contain("t.geom && j.geometry AND ST_Intersects(t.geom, j.geometry)");
        result.Sql.Should().NotContain("ST_Transform(j.geometry");
    }

    [Fact]
    public void BuildSpatialJoinQuery_WithGeometryStorage_KeepsRawJoinColumnForIndexFriendlyBbox()
    {
        var queryBuilder = CreateQueryBuilder();
        var targetQuery = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 7,
            Predicate = SpatialJoinPredicate.Intersects,
            MaxInputFeatures = 1_000
        };

        var result = queryBuilder.BuildSpatialJoinQuery(
            targetLayerId: 1, targetQuery, joinQuery, GeometryStorageType.Geometry);

        // Under Geometry storage the decoded operand is just the raw column, so the
        // GIST-friendly `j.geometry && ...` fast path is preserved.
        result.Sql.Should().Contain("t.geom && j.geometry AND ST_Intersects(t.geom, j.geometry)");
    }

    private static ParameterizedQuery BuildWideCluster(ClusterAlgorithm algorithm, double? eps, int? k)
    {
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [0x01],
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.EnvelopeIntersects,
                IsSimpleEnvelope = true,
                EnvelopeMinX = -30,
                EnvelopeMinY = 0,
                EnvelopeMaxX = 30,
                EnvelopeMaxY = 0
            }
        };
        return CreateQueryBuilder().BuildClusterQuery(1, query, new ClusterQuery
        {
            Algorithm = algorithm,
            Eps = eps,
            K = k,
            MinPoints = 2,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = false,
            MaxInputFeatures = 10
        });
    }

    private static int PlaneIndex(double originDegrees, double longitude, double metresPerDegree)
    {
        var metres = (longitude - originDegrees) * metresPerDegree;
        var tileCount = (int)Math.Ceiling((30d - originDegrees) * metresPerDegree / AzimuthalGroundPlane.PlaneTileMetres);
        var index = (int)Math.Floor(metres / AzimuthalGroundPlane.PlaneTileMetres);
        var maxIndex = Math.Max(tileCount - 1, 0);
        return Math.Min(Math.Max(index, 0), maxIndex);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void BuildSpatialJoinQuery_DWithinWithNonFiniteDistance_ThrowsArgumentException(double distanceMeters)
    {
        var queryBuilder = CreateQueryBuilder();
        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = 2,
            Predicate = SpatialJoinPredicate.DWithin,
            DistanceMeters = distanceMeters,
            MaxInputFeatures = 10
        };

        var act = () => queryBuilder.BuildSpatialJoinQuery(targetLayerId: 1, new FeatureQuery(), joinQuery);

        act.Should().Throw<ArgumentException>();
    }

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        return new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
    }
}

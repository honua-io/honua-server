// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed class WebMercatorLatitudeClampTests
{
    [UnitTheory]
    [InlineData("select")]
    [InlineData("gml")]
    [InlineData("geojson")]
    [InlineData("kml")]
    [InlineData("extent")]
    [InlineData("geobuf")]
    public void OutputReprojection_GeographicToWebMercator_ClampsBeforeTransform(string format)
    {
        var sql = Build(format, new FeatureQuery { SpatialReferenceSrid = 4326, OutputSrid = 102100 });

        AssertClipPrecedesTransform(sql, sourceSrid: 4326, targetSrid: 102100);
    }

    [UnitTest]
    public void OutputReprojection_GeographicToNonMercator_DoesNotClamp()
    {
        var sql = Build("select", new FeatureQuery { SpatialReferenceSrid = 4326, OutputSrid = 4269 });

        sql.Should().Contain("ST_Transform(geometry, 4269)");
        sql.Should().NotContain("ST_ClipByBox2D");
        sql.Should().NotContain("85.0511287798066");
    }

    [UnitTest]
    public void OutputReprojection_ProjectedToWebMercator_DoesNotClamp()
    {
        var sql = Build("select", new FeatureQuery { SpatialReferenceSrid = 26911, OutputSrid = 3857 });

        sql.Should().Contain("ST_Transform(geometry, 3857)");
        sql.Should().NotContain("ST_ClipByBox2D");
    }

    [UnitTest]
    public void SpatialFilter_GeographicIntoWebMercatorLayer_ClampsBeforeTransform()
    {
        var sql = Build("select", new FeatureQuery
        {
            SpatialReferenceSrid = 3857,
            SpatialFilter = SpatialFilter.Create([1, 2, 3], SpatialRelationship.Intersects, srid: 4326)
        });

        AssertClipPrecedesTransform(sql, sourceSrid: 4326, targetSrid: 3857);
    }

    [UnitTest]
    public void SpatialFilter_GeographicIntoProjectedLayer_ClipsToAreaOfUseInsteadOfMercatorBand()
    {
        var sql = Build("select", new FeatureQuery
        {
            SpatialReferenceSrid = 26911,
            SpatialFilter = SpatialFilter.Create([1, 2, 3], SpatialRelationship.Intersects, srid: 4326)
        });

        sql.Should().Contain("ST_Transform(");
        sql.Should().Contain("26911");
        sql.Should().Contain("postgis_srs(");
        sql.Should().Contain("ST_ClipByBox2D(f.g, a.box)");
        sql.Should().NotContain("85.0511287798066");
    }

    [UnitTest]
    public void MvtTile_GeographicLayer_ClampsBeforeTransform()
    {
        var sql = BuildMvtTile(new FeatureQuery { SpatialReferenceSrid = 4326 });

        AssertClipPrecedesTransform(sql, sourceSrid: 4326, targetSrid: 3857);
    }

    [UnitTest]
    public void MvtTile_UnknownLayerSrid_ClampsGeographicRowsByRuntimeSrid()
    {
        var sql = BuildMvtTile(new FeatureQuery());

        sql.Should().Contain("CASE WHEN ST_SRID(f.geometry) IN (");
        sql.Should().Contain("4326");
        sql.Should().Contain("ST_ClipByBox2D(");
        sql.Should().Contain("ST_MakeEnvelope(-180, -85.0511287798066, 180, 85.0511287798066, ST_SRID(f.geometry))");
        sql.Should().NotContain("ST_Transform(f.geometry, 3857)");
    }

    [UnitTest]
    public void MvtTile_CustomWebMercatorGridset_ClampsBeforeTransform()
    {
        var sql = BuildMvtTile(new FeatureQuery { SpatialReferenceSrid = 4326 }, WebMercatorGridset);

        AssertClipPrecedesTransform(sql, sourceSrid: 4326, targetSrid: 3857);
        sql.Should().NotContain("ST_Transform(f.geometry, 3857)");
    }

    [UnitTest]
    public void MvtTile_GeographicTileMatrix_DoesNotClamp()
    {
        var sql = BuildMvtTile(new FeatureQuery { SpatialReferenceSrid = 3857, OutputSrid = 4326 });

        sql.Should().Contain("ST_Transform(f.geometry, 4326)");
        sql.Should().NotContain("ST_ClipByBox2D");
    }

    [UnitTest]
    public void MvtTile_CustomGeographicGridset_ClampsBufferedEnvelopeToGeographicBounds()
    {
        var customGeographicGridset = new Honua.Core.Features.Tiles.GridGeometry
        {
            Id = "custom-crs84",
            Srid = 4326,
            IsGeographic = true,
            TopLeftX = -180.0,
            TopLeftY = 90.0,
            TileWidth = 256,
            TileHeight = 256,
            Levels = [new Honua.Core.Features.Tiles.GridLevel(0, 279541132.0143589, 0.703125, 2, 1)],
        };

        var sql = BuildMvtTile(new FeatureQuery { SpatialReferenceSrid = 3857 }, customGeographicGridset);

        sql.Should().Contain("ST_Intersection(ST_Expand(ST_MakeEnvelope(-180, -90, 0, 90, 4326), $2), ST_MakeEnvelope(-180, -90, 180, 90, 4326))");
    }

    [UnitTest]
    public void Select_PointLayerWithCrossSridEnvelopeOnlyFilter_RetainsStIntersects()
    {
        var sameSridSql = Build("select", new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            GeometryType = MetadataV2GeometryType.Point,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [1, 2, 3],
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.Intersects,
                IsSimpleEnvelope = true,
                AllowEnvelopeOnly = true
            }
        });
        sameSridSql.Should().Contain("geometry &&");
        sameSridSql.Should().NotContain("ST_Intersects");

        var crossSridSql = Build("select", new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            GeometryType = MetadataV2GeometryType.Point,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [1, 2, 3],
                Srid = 25833,
                SpatialRelationship = SpatialRelationship.Intersects,
                IsSimpleEnvelope = true,
                AllowEnvelopeOnly = true
            }
        });
        crossSridSql.Should().Contain("geometry &&");
        crossSridSql.Should().Contain("AND ST_Intersects(geometry, ");
        crossSridSql.Should().Contain("ST_Transform(");
    }

    private static readonly Honua.Core.Features.Tiles.GridGeometry WebMercatorGridset = new()
    {
        Id = "custom-web-mercator",
        Srid = 3857,
        IsGeographic = false,
        TopLeftX = -20037508.342789244,
        TopLeftY = 20037508.342789244,
        TileWidth = 256,
        TileHeight = 256,
        Levels = [new Honua.Core.Features.Tiles.GridLevel(0, 559082264.0287178, 156543.03392804097, 1, 1)],
    };

    private static string BuildMvtTile(FeatureQuery query, Honua.Core.Features.Tiles.GridGeometry? gridGeometry = null)
        => CreateQueryBuilder().BuildMvtTileQuery(
            1, 0, 0, 0,
            query,
            new Honua.Core.Features.Tiles.TileOptions { TileBuffer = 64, TileExtent = 4096 },
            new Honua.Core.Configuration.TileLimits(),
            Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType.Geometry,
            gridGeometry).Sql;

    private static string Build(string format, FeatureQuery query)
    {
        var builder = CreateQueryBuilder();
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "Layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [],
        };

        return format switch
        {
            "select" => builder.BuildSelectQuery(1, query).Sql,
            "gml" => builder.BuildSelectGmlQuery(1, query).Sql,
            "geojson" => builder.BuildSelectGeoJsonQuery(1, query).Sql,
            "kml" => builder.BuildSelectKmlQuery(1, query).Sql,
            "extent" => builder.BuildExtentQuery(1, query).Sql,
            "geobuf" => builder.BuildSelectGeobufQuery(resource, 1, query).Sql,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };
    }

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var pool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        return new FeatureQueryBuilder(pool, new GeometryProcessor());
    }

    private static void AssertClipPrecedesTransform(string sql, int sourceSrid, int targetSrid)
    {
        var envelope = $"ST_MakeEnvelope(-180, -85.0511287798066, 180, 85.0511287798066, {sourceSrid})";
        sql.Should().Contain("WHEN 'ST_Point' THEN");
        sql.Should().Contain("LEAST(GREATEST(ST_Y(");
        sql.Should().Contain("ST_ClipByBox2D(");
        sql.Should().Contain(envelope);
        sql.Should().Contain($", {targetSrid.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
    }
}

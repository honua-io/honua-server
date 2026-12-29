// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed class PostgresStorageMappedFeatureReaderP0SqlTests
{
    [UnitTest]
    public void BuildTemporalFilter_NativeTemporalColumn_EmitsIndexFriendlyDirectPredicate()
    {
        var resource = CreateResource(
            [new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime }]);
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime,
                Start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
                End = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero),
            }
        };

        var sql = typeof(PostgresStorageMappedFeatureReader)
            .GetMethod("BuildFeatureSelect", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(CreateReader(resource, attributesColumn: null), [query, false])!.ToString()!;

        sql.Should().Contain("\"observed_at\" >= $");
        sql.Should().Contain("\"observed_at\" <= $");
        sql.Should().NotContain("to_timestamp(");
        sql.Should().NotContain("COALESCE(\"observed_at\", \"observed_at\")");
    }

    [UnitTest]
    public void BuildTemporalFilter_JsonbTemporalColumn_RetainsEpochAwareWrapper()
    {
        var resource = CreateResource(
            [new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime }]);
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime,
                Start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            }
        };

        var sql = typeof(PostgresStorageMappedFeatureReader)
            .GetMethod("BuildFeatureSelect", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(CreateReader(resource, attributesColumn: "attributes"), [query, false])!.ToString()!;

        sql.Should().Contain("to_timestamp(");
        sql.Should().Contain("^-?[0-9]+$");
    }

    [UnitTest]
    public void BuildEncodedBinaryAttributeExpression_TemporalFields_UsesEpochAwareCast()
    {
        var resource = CreateResource(
            [
                new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime },
                new MetadataV2Field { Name = "recorded_on", Type = MetadataV2FieldType.Date },
            ]);
        var reader = CreateReader(resource, attributesColumn: "attributes");

        var sql = typeof(PostgresStorageMappedFeatureReader)
            .GetMethod("BuildGeobufSelect", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(reader, [new FeatureQuery()])!.ToString()!;

        sql.Should().Contain("to_timestamp(");
        sql.Should().Contain(")::date AS \"recorded_on\"");
    }

    [UnitTest]
    public void BuildTileSql_FullPassBelowSimplifyZoom_AppliesSimplification()
    {
        var sql = BuildFullTileSql(new TileLimits { MaxFeaturesPerTile = 0 });

        sql.Should().Contain("ST_SimplifyPreserveTopology(");
    }

    [UnitTest]
    public void BuildTileSql_FeatureCap_DropsRowsWithNonFiniteOrdinatesBeforeTheLimit()
    {
        var sql = BuildFullTileSql(new TileLimits { MaxFeaturesPerTile = 100 });

        var finiteFilter = sql.IndexOf(" AND " + FiniteGeometrySql.IsFinite("\"geom\"::geometry"), StringComparison.Ordinal);
        finiteFilter.Should().BePositive("a row served without geometry must not take a slot under the tile cap");
        finiteFilter.Should().BeLessThan(sql.IndexOf(" LIMIT ", StringComparison.Ordinal));
    }

    [UnitTest]
    public void BuildTileSql_LocalProjectionAtLowZoom_GuardsBothSpatialPredicates()
    {
        var sql = BuildFullTileSql(new TileLimits(), storageSrid: 3760, zoom: 0);

        var finite = FiniteGeometrySql.IsFinite("\"geom\"::geometry");
        sql.Should().Contain(finite, Exactly.Once());
        sql.Should().Contain($"CASE WHEN {finite} THEN ST_Transform(\"geom\"::geometry, 3857) && ")
            .And.Contain("AND ST_Intersects(ST_Transform(\"geom\"::geometry, 3857), ")
            .And.Contain(" ELSE FALSE END");
    }

    [UnitTest]
    public void BuildTileSql_OmittedAttributesWithSeparateObjectId_EmitsPublishedObjectId()
    {
        var sql = BuildTileSqlWithCustomObjectId(new TileSqlCase { Step = new MvtTileBudgetStep(2, 0d, true), Visibility = ObjectIdVisibility.Visible });

        sql.Should().Contain("\"objectid\"::bigint AS objectid");
        sql.Should().NotContain("\"gid\"::bigint AS objectid");
        sql.Should().Contain("SELECT \"gid\", \"geom\", \"objectid\"");
    }

    [UnitTest]
    public void BuildTileSql_ThinnedPointSampleWithSeparateObjectId_EmitsPublishedObjectId()
    {
        var sql = BuildTileSqlWithCustomObjectId(new TileSqlCase { Step = MvtTileBudgetStep.DensePoint, Visibility = ObjectIdVisibility.Visible, StorageSrid = 3857 });

        sql.Should().Contain("_pick.objectid");
        sql.Should().Contain("\"objectid\"::bigint AS objectid");
        sql.Should().Contain("DISTINCT ON (_pick._honua_row_key)");
        sql.Should().NotContain("\"gid\"::bigint AS objectid");
        sql.Should().NotContain("\n                    _pick._honua_row_key,");
    }

    [UnitTest]
    public void BuildTileSql_ThinnedPointGridWithSeparateObjectId_EmitsPublishedObjectId()
    {
        var sql = BuildTileSqlWithCustomObjectId(new TileSqlCase { Step = MvtTileBudgetStep.DensePoint, Visibility = ObjectIdVisibility.Visible, StorageSrid = 3760, Zoom = 0 });

        sql.Should().Contain("_mvt.objectid");
        sql.Should().Contain("\"objectid\"::bigint AS objectid");
        sql.Should().Contain("hashint8(_mvt._honua_row_key), _mvt._honua_row_key");
        sql.Should().NotContain("\"gid\"::bigint AS objectid");
        sql.Should().NotContain("\n                    _mvt._honua_row_key,");
    }

    [UnitTest]
    public void BuildTileSql_HiddenOrMaskedObjectId_OmitsObjectIdFromEveryTileShape()
    {
        var omittedHidden = BuildTileSqlWithCustomObjectId(new TileSqlCase { Step = new MvtTileBudgetStep(2, 0d, true), Visibility = ObjectIdVisibility.Hidden });
        var pointSampleMasked = BuildTileSqlWithCustomObjectId(new TileSqlCase { Step = MvtTileBudgetStep.DensePoint, Visibility = ObjectIdVisibility.Visible, MaskedFields = ["objectid"] });
        var pointGridHidden = BuildTileSqlWithCustomObjectId(new TileSqlCase { Step = MvtTileBudgetStep.DensePoint, Visibility = ObjectIdVisibility.Hidden, StorageSrid = 3760, Zoom = 0 });
        var fullHidden = BuildTileSqlWithCustomObjectId(new TileSqlCase { Step = MvtTileBudgetStep.Full, Visibility = ObjectIdVisibility.Hidden });

        omittedHidden.Should().NotContain("AS objectid");
        pointSampleMasked.Should().NotContain("AS objectid").And.NotContain("_pick.objectid");
        pointGridHidden.Should().NotContain("AS objectid").And.NotContain("_mvt.objectid");
        fullHidden.Should().NotContain("AS objectid").And.NotContain("\"objectid\"");
    }

    private enum ObjectIdVisibility
    {
        Visible,
        Hidden
    }

    private sealed record TileSqlCase
    {
        public required MvtTileBudgetStep Step { get; init; }
        public required ObjectIdVisibility Visibility { get; init; }
        public int StorageSrid { get; init; } = 3857;
        public string[]? MaskedFields { get; init; }
        public int Zoom { get; init; } = 5;
    }

    private static string BuildTileSqlWithCustomObjectId(TileSqlCase tileCase)
    {
        var resource = CreateResource(
        [
            new MetadataV2Field { Name = "gid", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Hidden = tileCase.Visibility == ObjectIdVisibility.Hidden },
            new MetadataV2Field { Name = "label", Type = MetadataV2FieldType.String },
        ]);
        var pool = new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>());
        var mapping = new FeatureStorageMapping(
            TableName: "secure_features", PrimaryKeyColumn: "gid", GeometryColumn: "geom",
            AttributesColumn: null, StorageSrid: tileCase.StorageSrid);
        var reader = new PostgresStorageMappedFeatureReader(Substitute.For<IAdoNetDatabaseConnectionProvider>(), pool, resource, mapping, null, null, new(null, null, null, null));
        var query = new FeatureQuery { SpatialReferenceSrid = 3857, EnforcedMaskedFields = tileCase.MaskedFields is null ? null : [.. tileCase.MaskedFields] };
        var tileRequest = new MvtTileRequest
        {
            LayerId = 1,
            X = 0,
            Y = 0,
            Z = tileCase.Zoom,
            Query = query,
            TileOptions = new TileOptions { SimplifyZoom = 10, TileBuffer = 64, TileExtent = 4096 },
            TileLimits = new TileLimits { MaxFeaturesPerTile = 100 }
        };
        var spec = typeof(PostgresStorageMappedFeatureReader)
            .GetMethod("ResolveTileBuildSpec", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(reader, [tileRequest, query])!;
        return typeof(PostgresStorageMappedFeatureReader)
            .GetMethod("BuildMvtTileSql", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(reader, [spec, tileCase.Step])!.ToString()!;
    }

    private static string BuildFullTileSql(TileLimits limits, int storageSrid = 3857, int zoom = 5)
    {
        var reader = CreateReader(CreateResource([]), storageSrid: storageSrid);
        var query = new FeatureQuery { SpatialReferenceSrid = 3857 };
        var tileRequest = new MvtTileRequest
        {
            LayerId = 1,
            X = 0,
            Y = 0,
            Z = zoom,
            Query = query,
            TileOptions = new TileOptions { SimplifyZoom = 10, TileBuffer = 64, TileExtent = 4096 },
            TileLimits = limits
        };
        var spec = typeof(PostgresStorageMappedFeatureReader)
            .GetMethod("ResolveTileBuildSpec", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(reader, [tileRequest, query])!;
        return typeof(PostgresStorageMappedFeatureReader)
            .GetMethod("BuildMvtTileSql", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(reader, [spec, MvtTileBudgetStep.Full])!.ToString()!;
    }

    private static MetadataV2Object CreateResource(MetadataV2Field[] fields)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-p0", Name = "p0_layer" },
            SchemaFields = fields
        };

    private static PostgresStorageMappedFeatureReader CreateReader(
        MetadataV2Object resource,
        string? attributesColumn = null,
        int? storageSrid = null)
        => new(
            Substitute.For<IAdoNetDatabaseConnectionProvider>(),
            new DefaultObjectPoolProvider().Create(
                new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
            resource,
            new FeatureStorageMapping(
                TableName: "secure_features",
                PrimaryKeyColumn: "objectid",
                GeometryColumn: "geom",
                AttributesColumn: attributesColumn,
                StorageSrid: storageSrid),
            connection: null,
            connectionEncryptionService: null,
            readSecurity: new(null, null, null, null));
}

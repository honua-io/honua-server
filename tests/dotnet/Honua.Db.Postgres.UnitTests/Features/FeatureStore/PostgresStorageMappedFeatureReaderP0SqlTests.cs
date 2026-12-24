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

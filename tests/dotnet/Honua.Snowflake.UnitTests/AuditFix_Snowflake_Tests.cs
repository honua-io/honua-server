// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Snowflake.Features.FeatureStore.Services;

namespace Honua.Db.Snowflake.Tests;

[Trait("Tier", "Fast")]
public sealed class AuditFix_Snowflake_Tests
{
    private static readonly IReadOnlyList<string> Attributes = ["NAME"];

    private static SnowflakeLayerMapping BuildMapping(SnowflakeGeometryColumnType columnType, int? srid)
    {
        var storage = new LayerStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            CatalogName: null,
            DatabaseName: "ANALYTICS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: srid,
            ProviderOptions: new Dictionary<string, string>
            {
                [SnowflakeProviderOptions.GeometryType] = columnType == SnowflakeGeometryColumnType.Geometry ? "geometry" : "geography"
            });
        return SnowflakeLayerMapping.FromStorage(1, storage);
    }

    [Fact]
    public void BuildSelectQuery_GeometryColumnWithoutSrid_EmitsIntegerSridZeroInToGeometry()
    {
        var mapping = BuildMapping(SnowflakeGeometryColumnType.Geometry, srid: null);
        var filter = SpatialFilter.Create(
            geometry: [0x01, 0x01, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            spatialRelationship: SpatialRelationship.Intersects,
            srid: null,
            isSimpleEnvelope: false);

        var result = SnowflakeFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { SpatialFilter = filter },
            Attributes);

        Assert.DoesNotContain("TO_GEOMETRY(?, TRUE)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("TO_GEOMETRY(?, 0, TRUE)", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_OffsetWithoutLimit_EmitsLimitNullBeforeOffset()
    {
        var mapping = BuildMapping(SnowflakeGeometryColumnType.Geography, srid: 4326);

        var result = SnowflakeFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { Offset = 10, Limit = null },
            Attributes);

        Assert.Contains("LIMIT NULL OFFSET 10", result.Sql, StringComparison.Ordinal);
    }
}

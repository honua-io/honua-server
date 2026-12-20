// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Snowflake.Features.FeatureStore.Services;

internal sealed record SnowflakeLayerMapping
{
    public required int LayerId { get; init; }

    public required string TableName { get; init; }

    public string? SchemaName { get; init; }

    public string? DatabaseName { get; init; }

    public required string PrimaryKeyColumn { get; init; }

    public string? GeometryColumn { get; init; }

    public int? Srid { get; init; }

    public required SnowflakeGeometryColumnType GeometryColumnType { get; init; }

    public string QuotedTableReference
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(DatabaseName))
            {
                parts.Add(SnowflakeIdentifier.Quote(DatabaseName));
            }
            if (!string.IsNullOrWhiteSpace(SchemaName))
            {
                parts.Add(SnowflakeIdentifier.Quote(SchemaName));
            }
            parts.Add(SnowflakeIdentifier.Quote(TableName));
            return string.Join('.', parts);
        }
    }

    public string QuotedPrimaryKeyColumn => SnowflakeIdentifier.Quote(PrimaryKeyColumn);

    public string? QuotedGeometryColumn =>
        GeometryColumn is null ? null : SnowflakeIdentifier.Quote(GeometryColumn);

    public string SpatialConstructor => GeometryColumnType == SnowflakeGeometryColumnType.Geometry
        ? "TO_GEOMETRY"
        : "TO_GEOGRAPHY";

    public static SnowflakeLayerMapping FromStorage(int layerId, LayerStorageMapping storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return FromStorage(layerId, storage.ToFeatureStorageMapping());
    }

    public static SnowflakeLayerMapping FromStorage(int layerId, FeatureStorageMapping storage)
    {
        ArgumentNullException.ThrowIfNull(storage);

        var errors = storage.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException(
                $"Invalid storage mapping for Snowflake layer {layerId}: {string.Join("; ", errors)}",
                nameof(storage));
        }

        // A shared-table discriminator must constrain every read. This provider does not
        // emit that predicate, so accepting the binding would return other layers' rows.
        if (!string.IsNullOrWhiteSpace(storage.LayerDiscriminatorColumn))
        {
            var column = storage.LayerDiscriminatorColumn.Trim();
            var value = storage.LayerDiscriminatorValue?.ToString(CultureInfo.InvariantCulture) ?? "(missing)";
            throw new ArgumentException(
                $"Snowflake layer {layerId} declares storage layer discriminator '{column}' = {value}, "
                + "but this provider cannot enforce a shared-table discriminator. Remove layerDiscriminatorColumn "
                + "from the Metadata v2 storage binding, or bind the layer to a table that contains only this layer's rows.",
                nameof(storage));
        }

        SnowflakeIdentifier.EnsureValid(storage.TableName, "table name");
        if (!string.IsNullOrWhiteSpace(storage.SchemaName))
        {
            SnowflakeIdentifier.EnsureValid(storage.SchemaName!, "schema name");
        }
        var databaseName = ResolveDatabaseName(storage);
        SnowflakeIdentifier.EnsureValid(storage.PrimaryKeyColumn, "primary key column");
        if (!string.IsNullOrWhiteSpace(storage.GeometryColumn))
        {
            SnowflakeIdentifier.EnsureValid(storage.GeometryColumn!, "geometry column");
        }

        var columnType = ResolveGeometryColumnType(storage.ProviderOptions);
        var resolvedSrid = ResolveSrid(layerId, storage, columnType);

        return new SnowflakeLayerMapping
        {
            LayerId = layerId,
            TableName = storage.TableName,
            SchemaName = storage.SchemaName,
            DatabaseName = databaseName,
            PrimaryKeyColumn = storage.PrimaryKeyColumn,
            GeometryColumn = storage.GeometryColumn,
            Srid = resolvedSrid,
            GeometryColumnType = columnType
        };
    }

    private static string? ResolveDatabaseName(FeatureStorageMapping storage)
    {
        // Snowflake routes by database.schema.table; prefer DatabaseName, falling back to
        // CatalogName when callers populated only the generic catalog qualifier.
        var databaseName = !string.IsNullOrWhiteSpace(storage.DatabaseName)
            ? storage.DatabaseName
            : storage.CatalogName;
        if (!string.IsNullOrWhiteSpace(databaseName))
        {
            SnowflakeIdentifier.EnsureValid(databaseName, "database name");
        }

        return databaseName;
    }

    private static int? ResolveSrid(
        int layerId,
        FeatureStorageMapping storage,
        SnowflakeGeometryColumnType columnType)
    {
        if (string.IsNullOrWhiteSpace(storage.GeometryColumn) || columnType != SnowflakeGeometryColumnType.Geography)
        {
            return storage.StorageSrid;
        }

        if (storage.StorageSrid is int configured && configured != SpatialConstants.DefaultSrid)
        {
            throw new ArgumentException(
                $"Snowflake GEOGRAPHY layer {layerId} requires WGS 84 (EPSG:{SpatialConstants.DefaultSrid}) SRID, "
                + $"but storage SRID {configured} was configured. Use SRID {SpatialConstants.DefaultSrid} or set "
                + $"'{SnowflakeProviderOptions.GeometryType}' to 'geometry'.");
        }

        return SpatialConstants.DefaultSrid;
    }

    private static SnowflakeGeometryColumnType ResolveGeometryColumnType(IReadOnlyDictionary<string, string> options)
    {
        if (options.TryGetValue(SnowflakeProviderOptions.GeometryType, out var raw))
        {
            return raw.Trim().ToLowerInvariant() switch
            {
                "geometry" => SnowflakeGeometryColumnType.Geometry,
                "geography" => SnowflakeGeometryColumnType.Geography,
                _ => throw new ArgumentException(
                    $"Unsupported Snowflake provider option '{SnowflakeProviderOptions.GeometryType}'='{raw}'. Expected 'geometry' or 'geography'.")
            };
        }

        // Snowflake's flagship spatial type is GEOGRAPHY (WGS84); default to it.
        return SnowflakeGeometryColumnType.Geography;
    }
}

internal enum SnowflakeGeometryColumnType
{
    Geography,

    Geometry
}

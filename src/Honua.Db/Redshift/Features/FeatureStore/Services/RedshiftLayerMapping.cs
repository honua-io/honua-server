// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Redshift.Features.FeatureStore.Services;

internal sealed record RedshiftLayerMapping
{
    public required int LayerId { get; init; }

    public required string TableName { get; init; }

    public string? SchemaName { get; init; }

    public required string PrimaryKeyColumn { get; init; }

    public string? GeometryColumn { get; init; }

    public int? Srid { get; init; }

    public required RedshiftGeometryColumnType GeometryColumnType { get; init; }

    public string QuotedTableReference
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(SchemaName))
            {
                parts.Add(RedshiftIdentifier.Quote(SchemaName));
            }
            parts.Add(RedshiftIdentifier.Quote(TableName));
            return string.Join('.', parts);
        }
    }

    public string QuotedPrimaryKeyColumn => RedshiftIdentifier.Quote(PrimaryKeyColumn);

    public string? QuotedGeometryColumn =>
        GeometryColumn is null ? null : RedshiftIdentifier.Quote(GeometryColumn);

    public static RedshiftLayerMapping FromStorage(int layerId, LayerStorageMapping storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return FromStorage(layerId, storage.ToFeatureStorageMapping());
    }

    public static RedshiftLayerMapping FromStorage(int layerId, FeatureStorageMapping storage)
    {
        ArgumentNullException.ThrowIfNull(storage);

        var errors = storage.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException(
                $"Invalid storage mapping for Redshift layer {layerId}: {string.Join("; ", errors)}",
                nameof(storage));
        }

        // A shared-table discriminator must constrain every read. This provider does not
        // emit that predicate, so accepting the binding would return other layers' rows.
        if (!string.IsNullOrWhiteSpace(storage.LayerDiscriminatorColumn))
        {
            var column = storage.LayerDiscriminatorColumn.Trim();
            var value = storage.LayerDiscriminatorValue?.ToString(CultureInfo.InvariantCulture) ?? "(missing)";
            throw new ArgumentException(
                $"Redshift layer {layerId} declares storage layer discriminator '{column}' = {value}, "
                + "but this provider cannot enforce a shared-table discriminator. Remove layerDiscriminatorColumn "
                + "from the Metadata v2 storage binding, or bind the layer to a table that contains only this layer's rows.",
                nameof(storage));
        }

        RedshiftIdentifier.EnsureValid(storage.TableName, "table name");
        if (!string.IsNullOrWhiteSpace(storage.SchemaName))
        {
            RedshiftIdentifier.EnsureValid(storage.SchemaName!, "schema name");
        }
        RedshiftIdentifier.EnsureValid(storage.PrimaryKeyColumn, "primary key column");
        if (!string.IsNullOrWhiteSpace(storage.GeometryColumn))
        {
            RedshiftIdentifier.EnsureValid(storage.GeometryColumn!, "geometry column");
        }

        var columnType = ResolveGeometryColumnType(storage.ProviderOptions);
        var resolvedSrid = ResolveSrid(layerId, storage, columnType);

        return new RedshiftLayerMapping
        {
            LayerId = layerId,
            TableName = storage.TableName,
            SchemaName = storage.SchemaName,
            PrimaryKeyColumn = storage.PrimaryKeyColumn,
            GeometryColumn = storage.GeometryColumn,
            Srid = resolvedSrid,
            GeometryColumnType = columnType
        };
    }

    private static int? ResolveSrid(
        int layerId,
        FeatureStorageMapping storage,
        RedshiftGeometryColumnType columnType)
    {
        if (string.IsNullOrWhiteSpace(storage.GeometryColumn) || columnType != RedshiftGeometryColumnType.Geography)
        {
            return storage.StorageSrid;
        }

        if (storage.StorageSrid is int configured && configured != SpatialConstants.DefaultSrid)
        {
            throw new ArgumentException(
                $"Redshift GEOGRAPHY layer {layerId} requires WGS 84 (EPSG:{SpatialConstants.DefaultSrid}) SRID, "
                + $"but storage SRID {configured} was configured. Use SRID {SpatialConstants.DefaultSrid} or set "
                + $"'{RedshiftProviderOptions.GeometryType}' to 'geometry'.");
        }

        return SpatialConstants.DefaultSrid;
    }

    private static RedshiftGeometryColumnType ResolveGeometryColumnType(IReadOnlyDictionary<string, string> options)
    {
        if (options.TryGetValue(RedshiftProviderOptions.GeometryType, out var raw))
        {
            return raw.Trim().ToLowerInvariant() switch
            {
                "geometry" => RedshiftGeometryColumnType.Geometry,
                "geography" => RedshiftGeometryColumnType.Geography,
                _ => throw new ArgumentException(
                    $"Unsupported Redshift provider option '{RedshiftProviderOptions.GeometryType}'='{raw}'. Expected 'geometry' or 'geography'.")
            };
        }

        return RedshiftGeometryColumnType.Geometry;
    }
}

internal enum RedshiftGeometryColumnType
{
    Geometry,

    Geography
}

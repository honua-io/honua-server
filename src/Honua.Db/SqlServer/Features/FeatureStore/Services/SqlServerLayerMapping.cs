// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.SqlServer.Features.FeatureStore.Services;

internal sealed record SqlServerLayerMapping
{
    public required int LayerId { get; init; }

    public required string TableName { get; init; }

    public string? SchemaName { get; init; }

    public string? CatalogName { get; init; }

    public required string PrimaryKeyColumn { get; init; }

    public string? GeometryColumn { get; init; }

    public int? Srid { get; init; }

    public int? AdvertisedSrid { get; init; }

    public required SqlServerGeometryColumnType GeometryColumnType { get; init; }

    public string QuotedTableReference
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(CatalogName))
            {
                parts.Add(SqlServerIdentifier.Quote(CatalogName));
            }
            parts.Add(SqlServerIdentifier.Quote(string.IsNullOrWhiteSpace(SchemaName) ? "dbo" : SchemaName));
            parts.Add(SqlServerIdentifier.Quote(TableName));
            return string.Join('.', parts);
        }
    }

    public string QuotedPrimaryKeyColumn => SqlServerIdentifier.Quote(PrimaryKeyColumn);

    public string? QuotedGeometryColumn =>
        GeometryColumn is null ? null : SqlServerIdentifier.Quote(GeometryColumn);

    public string GeometryTypeToken => GeometryColumnType == SqlServerGeometryColumnType.Geography
        ? "geography"
        : "geometry";

    public bool MatchesStorageSrid(int srid)
        => Srid is int storageSrid
            && SpatialReferenceExtensions.NormalizeWebMercatorSrid(storageSrid)
               == SpatialReferenceExtensions.NormalizeWebMercatorSrid(srid);

    public static SqlServerLayerMapping FromStorage(int layerId, LayerStorageMapping storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return FromStorage(layerId, storage.ToFeatureStorageMapping());
    }

    public static SqlServerLayerMapping FromStorage(int layerId, FeatureStorageMapping storage, int? advertisedSrid = null)
    {
        ArgumentNullException.ThrowIfNull(storage);

        var errors = storage.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException(
                $"Invalid storage mapping for SQL Server layer {layerId}: {string.Join("; ", errors)}",
                nameof(storage));
        }

        // A shared-table discriminator must constrain every read and write. This provider does not
        // emit that predicate, so accepting the binding would expose or mutate other layers' rows.
        if (!string.IsNullOrWhiteSpace(storage.LayerDiscriminatorColumn))
        {
            var column = storage.LayerDiscriminatorColumn.Trim();
            var value = storage.LayerDiscriminatorValue?.ToString(CultureInfo.InvariantCulture) ?? "(missing)";
            throw new ArgumentException(
                $"SQL Server layer {layerId} declares storage layer discriminator '{column}' = {value}, "
                + "but this provider cannot enforce a shared-table discriminator. Remove layerDiscriminatorColumn "
                + "from the Metadata v2 storage binding, or bind the layer to a table that contains only this layer's rows.",
                nameof(storage));
        }

        SqlServerIdentifier.EnsureValid(storage.TableName, "table name");
        if (!string.IsNullOrWhiteSpace(storage.SchemaName))
        {
            SqlServerIdentifier.EnsureValid(storage.SchemaName!, "schema name");
        }
        if (!string.IsNullOrWhiteSpace(storage.CatalogName))
        {
            SqlServerIdentifier.EnsureValid(storage.CatalogName!, "catalog name");
        }
        SqlServerIdentifier.EnsureValid(storage.PrimaryKeyColumn, "primary key column");
        if (!string.IsNullOrWhiteSpace(storage.GeometryColumn))
        {
            SqlServerIdentifier.EnsureValid(storage.GeometryColumn!, "geometry column");
        }

        var columnType = ResolveGeometryColumnType(storage.ProviderOptions);

        return new SqlServerLayerMapping
        {
            LayerId = layerId,
            TableName = storage.TableName,
            SchemaName = storage.SchemaName,
            CatalogName = storage.CatalogName,
            PrimaryKeyColumn = storage.PrimaryKeyColumn,
            GeometryColumn = storage.GeometryColumn,
            Srid = storage.StorageSrid,
            AdvertisedSrid = advertisedSrid,
            GeometryColumnType = columnType
        };
    }

    private static SqlServerGeometryColumnType ResolveGeometryColumnType(IReadOnlyDictionary<string, string> options)
    {
        if (options.TryGetValue(SqlServerProviderOptions.GeometryType, out var raw))
        {
            return raw.Trim().ToLowerInvariant() switch
            {
                "geometry" => SqlServerGeometryColumnType.Geometry,
                "geography" => SqlServerGeometryColumnType.Geography,
                _ => throw new ArgumentException(
                    $"Unsupported SQL Server provider option '{SqlServerProviderOptions.GeometryType}'='{raw}'. Expected 'geometry' or 'geography'.")
            };
        }

        return SqlServerGeometryColumnType.Geometry;
    }
}

internal enum SqlServerGeometryColumnType
{
    Geometry,

    Geography
}

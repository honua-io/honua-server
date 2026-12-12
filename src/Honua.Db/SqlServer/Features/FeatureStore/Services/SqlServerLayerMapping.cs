// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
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

    private Dictionary<string, string>? SourceColumns { get; init; }

    public string QuoteColumn(string field)
        => SourceColumns?.TryGetValue(field, out var source) == true ? source : SqlServerIdentifier.QuoteAttribute(field);

    // SQL Server resolves a bare ORDER BY name against SELECT aliases before source columns.
    public string OrderColumn(string field)
        => SourceColumns is null ? QuoteColumn(field) : $"{SqlServerIdentifier.Quote(TableName)}.{QuoteColumn(field)}";

    public string ProjectAttribute(string field)
    {
        var alias = SqlServerIdentifier.QuoteAttribute(field);
        return SourceColumns?.TryGetValue(field, out var source) == true ? $"{source} AS {alias}" : alias;
    }

    public string QuotedPrimaryKeyColumn => QuoteColumn(PrimaryKeyColumn);

    public string? QuotedGeometryColumn =>
        GeometryColumn is null ? null : QuoteColumn(GeometryColumn);

    public string GeometryTypeToken => GeometryColumnType == SqlServerGeometryColumnType.Geography
        ? "geography"
        : "geometry";

    public static SqlServerLayerMapping FromBinding(int layerId, FeatureStorageMapping storage, MetadataV2Object resource)
    {
        Dictionary<string, string>? columns = null;
        foreach (var field in resource.SchemaFields)
        {
            if (field.SourceColumn is { } source && !string.Equals(source, field.Name, StringComparison.Ordinal))
            {
                columns ??= new(StringComparer.OrdinalIgnoreCase);
                columns.Add(field.Name, SqlServerIdentifier.QuoteSourceColumn(source));
            }
        }

        if (columns is null)
        {
            return FromStorage(layerId, storage, resource.ReadSrid());
        }

        // A binding can specify the physical key or geometry, while inferred storage
        // uses the public field name. Keep the latter for query and edit validation.
        var key = resource.FindPrimaryIdField();
        var geometry = resource.FindPrimaryGeometryField();
        var logical = storage with
        {
            PrimaryKeyColumn = key?.SourceColumn is { } pk && pk.Equals(storage.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase)
                ? key.Name : storage.PrimaryKeyColumn,
            GeometryColumn = geometry?.SourceColumn is { } shape && shape.Equals(storage.GeometryColumn, StringComparison.OrdinalIgnoreCase)
                ? geometry.Name : storage.GeometryColumn
        };
        var mapping = FromStorage(layerId, logical, resource.ReadSrid()) with { SourceColumns = columns };
        mapping.ValidateSourceColumns(resource);
        return mapping;
    }

    private void ValidateSourceColumns(MetadataV2Object resource)
    {
        // SQL Server rejects duplicate targets in edits and ORDER BY clauses.
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { QuotedPrimaryKeyColumn };
        if (QuotedGeometryColumn is { } geometryColumn && !targets.Add(geometryColumn))
        {
            throw new ArgumentException("The primary key and geometry require distinct source columns.", nameof(resource));
        }

        foreach (var field in resource.SchemaFields)
        {
            if (field.Name.Equals(PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase) ||
                field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
            {
                continue;
            }

            if (!targets.Add(QuoteColumn(field.Name)))
            {
                throw new ArgumentException($"Field '{field.Name}' maps to a column already used by another field.", nameof(resource));
            }
        }
    }

    public bool MatchesStorageSrid(int srid)
        => Srid is int storageSrid && AreEquivalentSrids(storageSrid, srid);

    public static bool AreEquivalentSrids(int left, int right)
        => SpatialReferenceExtensions.NormalizeWebMercatorSrid(left)
            == SpatialReferenceExtensions.NormalizeWebMercatorSrid(right);

    public static SqlServerLayerMapping FromStorage(int layerId, LayerStorageMapping storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return FromStorage(layerId, storage.ToFeatureStorageMapping());
    }

    public static SqlServerLayerMapping FromStorage(int layerId, FeatureStorageMapping storage, int? advertisedSrid = null)
    {
        ArgumentNullException.ThrowIfNull(storage);

        if (!string.IsNullOrWhiteSpace(storage.LayerDiscriminatorColumn) || storage.StoresAttributesAsDocument)
        {
            throw new NotSupportedException(
                "SQL Server requires a dedicated table or view with individual attribute columns. " +
                "Layer discriminators and document attributes are unsupported.");
        }

        var errors = storage.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException(
                $"Invalid storage mapping for SQL Server layer {layerId}: {string.Join("; ", errors)}",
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

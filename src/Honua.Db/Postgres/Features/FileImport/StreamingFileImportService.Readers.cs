// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Globalization;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Features;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private IAsyncEnumerable<IFeature> ReadShapefileStreamingAsync(
        ShapefileScratch shapefile,
        int? sourceSrid,
        CancellationToken cancellationToken)
        => ShapefileFeatureReader.ReadAsync(
            new ShapefileSource(shapefile.ShpPath, shapefile.TextEncoding.Encoding, _limits) { SourceSrid = sourceSrid }, cancellationToken);

    private async IAsyncEnumerable<IFeature> ReadGeoPackageStreamingAsync(
        Stream stream,
        string? sourceLayer,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        GeoPackageScratch? scratch = null;
        var filePath = (stream as FileStream)?.Name;
        var ownsScratch = false;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            scratch = await PrepareGeoPackageScratchAsync(stream, cancellationToken);
            filePath = scratch.FilePath;
            ownsScratch = true;
        }

        try
        {
            await foreach (var feature in ReadGeoPackageStreamingAsync(filePath, sourceLayer, cancellationToken))
            {
                yield return feature;
            }
        }
        finally
        {
            if (ownsScratch)
            {
                CleanupGeoPackageScratch(scratch);
            }
        }
    }

    private static async IAsyncEnumerable<IFeature> ReadGeoPackageStreamingAsync(
        string filePath,
        string? sourceLayer,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var layers = await GetGeoPackageLayersAsync(filePath, cancellationToken);
        var layer = ResolveGeoPackageImportLayer(layers, sourceLayer);
        await foreach (var feature in ReadGeoPackageLayerAsync(filePath, layer, cancellationToken))
        {
            yield return feature;
        }
    }

    private const int MaxListedGeoPackageLayers = 20;
    private const int MaxGeoPackageLayerNameLength = 129;
    private const int MaxGeoPackageLayers = 1_000;
    private const int MaxGeoPackageSpatialRefSysRows = 20_000;

    // The named layer when sourceLayer is given; otherwise the only layer. The messages name the file's layers and
    // say how to choose one, because they are returned to the caller as the import error.
    private static GeoPackageLayerInfo ResolveGeoPackageImportLayer(IReadOnlyList<GeoPackageLayerInfo> layers, string? sourceLayer)
    {
        if (layers.Count == 0)
            throw new InvalidDataException("GeoPackage does not contain any feature layers.");
        // Names come from the uploaded file; list only bounded, printable ones.
        var layerNames = string.Join(", ", layers.Take(MaxListedGeoPackageLayers).Select(layer =>
                IsListableGeoPackageLayerName(layer.TableName) ? layer.TableName : "[unlisted layer name]"))
            + (layers.Count > MaxListedGeoPackageLayers ? $" and {layers.Count - MaxListedGeoPackageLayers} more" : string.Empty);
        if (sourceLayer is { Length: > MaxGeoPackageLayerNameLength })
            throw new InvalidDataException($"sourceLayer must be at most {MaxGeoPackageLayerNameLength} characters. The GeoPackage's layers are: {layerNames}.");
        if (!string.IsNullOrWhiteSpace(sourceLayer))
        {
            return layers.FirstOrDefault(layer => string.Equals(layer.TableName, sourceLayer, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(
                    $"GeoPackage has no feature layer named '{sourceLayer}'. Its layers are: {layerNames}. Choose one with sourceLayer.");
        }

        return layers.Count == 1
            ? layers[0]
            : throw new InvalidDataException(
                $"This GeoPackage has {layers.Count} feature layers ({layerNames}); choose one with sourceLayer.");
    }

    private static async IAsyncEnumerable<IFeature> ReadGeoPackageLayerAsync(
        string filePath,
        GeoPackageLayerInfo layer,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var connection = await OpenGeoPackageReadOnlyAsync(filePath, cancellationToken);

        var ordinaryColumns = await RequireGeoPackageTableAsync(connection, layer.TableName, cancellationToken);
        if (ordinaryColumns.Count == 0)
        {
            throw new InvalidDataException("GeoPackage feature table does not contain any ordinary columns.");
        }

        var columnProjection = string.Join(", ", ordinaryColumns.Select(SqlIdentifier.QuoteIdentifier));
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {columnProjection} FROM {SqlIdentifier.QuoteIdentifier(layer.TableName)}";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var geometryOrdinal = ResolveGeometryColumnOrdinal(ordinaryColumns, layer);
        var rows = new GeoPackageRows(geometryOrdinal, layer.Srid);
        var rowIndex = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return rows.Read(reader, rowIndex++);
        }
    }

    private readonly record struct GeoPackageTableRowLimit(string TableName, int MaxRows);

    private static async Task<IReadOnlyList<GeoPackageLayerInfo>> GetGeoPackageLayersAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenGeoPackageReadOnlyAsync(filePath, cancellationToken);
        var hasSpatialRefSys = await ValidateGeoPackageMetadataTablesAsync(connection, cancellationToken);
        var layers = await ReadGeoPackageLayerRowsAsync(connection, cancellationToken);
        var authorities = hasSpatialRefSys ? await ReadGeoPackageAuthoritiesAsync(connection, layers, cancellationToken) : [];
        return
        [
            .. layers.Select(layer =>
            {
                var authority = layer.SrsId is { } srsId ? authorities.GetValueOrDefault(srsId) : default;
                return new GeoPackageLayerInfo(
                    layer.TableName,
                    layer.GeometryColumn,
                    ResolveGeoPackageSrid(layer.SrsId, authority.Organization, authority.CoordinateSystemId));
            })
        ];
    }

    private readonly record struct GeoPackageLayerRow(string TableName, string GeometryColumn, long? SrsId);

    private readonly record struct GeoPackageAuthority(string? Organization, int? CoordinateSystemId);

    // The first row of each coordinate system a layer uses, read in one pass over the table.
    private static async Task<Dictionary<long, GeoPackageAuthority>> ReadGeoPackageAuthoritiesAsync(
        SqliteConnection connection,
        IReadOnlyList<GeoPackageLayerRow> layers,
        CancellationToken cancellationToken)
    {
        var used = layers.Select(layer => layer.SrsId).ToHashSet();
        var authorities = new Dictionary<long, GeoPackageAuthority>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT srs_id, organization, organization_coordsys_id FROM main.gpkg_spatial_ref_sys";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.GetValue(0) is long srsId && used.Contains(srsId) && !authorities.ContainsKey(srsId))
            {
                authorities.Add(srsId, new GeoPackageAuthority(
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    ReadNullableInt32(reader, 2)));
            }
        }

        return authorities;
    }

    private static async Task<bool> ValidateGeoPackageMetadataTablesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await RequireGeoPackageTableAsync(connection, "gpkg_contents", cancellationToken);
        await RequireGeoPackageTableAsync(connection, "gpkg_geometry_columns", cancellationToken);
        await EnsureGeoPackageMetadataRowLimitAsync(
            connection, new GeoPackageTableRowLimit("gpkg_contents", MaxGeoPackageLayers), cancellationToken);
        await EnsureGeoPackageMetadataRowLimitAsync(
            connection, new GeoPackageTableRowLimit("gpkg_geometry_columns", MaxGeoPackageLayers), cancellationToken);
        var hasSpatialRefSys = await GeoPackageSpatialRefSysTableExistsAsync(connection, cancellationToken);
        if (hasSpatialRefSys)
        {
            await EnsureGeoPackageMetadataRowLimitAsync(
                connection,
                new GeoPackageTableRowLimit("gpkg_spatial_ref_sys", MaxGeoPackageSpatialRefSysRows),
                cancellationToken);
        }

        return hasSpatialRefSys;
    }

    private static readonly string _geoPackageLayersSql =
        $"""
        SELECT DISTINCT c.table_name, g.column_name, g.srs_id
        FROM (SELECT DISTINCT table_name FROM main.gpkg_contents WHERE data_type = 'features' LIMIT {MaxGeoPackageLayers + 1}) c
        JOIN (SELECT DISTINCT table_name, column_name, srs_id FROM main.gpkg_geometry_columns LIMIT {MaxGeoPackageLayers + 1}) g
            ON c.table_name = g.table_name
        ORDER BY c.table_name
        LIMIT {MaxGeoPackageLayers + 1}
        """;

    private static async Task<IReadOnlyList<GeoPackageLayerRow>> ReadGeoPackageLayerRowsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = _geoPackageLayersSql;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var layers = new List<GeoPackageLayerRow>();

        while (await reader.ReadAsync(cancellationToken))
        {
            if (layers.Count >= MaxGeoPackageLayers)
            {
                throw new InvalidDataException(
                    $"GeoPackage exceeds the maximum of {MaxGeoPackageLayers:N0} feature layers.");
            }

            layers.Add(new GeoPackageLayerRow(
                ReadRequiredMetadataName(reader, 0, "table_name"),
                ReadRequiredMetadataName(reader, 1, "column_name"),
                ReadNullableInt64(reader, 2)));
        }

        return layers;
    }

    private static int ResolveGeometryColumnOrdinal(
        IReadOnlyList<string> ordinaryColumns,
        GeoPackageLayerInfo layer)
    {
        for (var i = 0; i < ordinaryColumns.Count; i++)
        {
            if (string.Equals(ordinaryColumns[i], layer.GeometryColumn, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new InvalidDataException(
            $"GeoPackage layer '{layer.TableName}' is missing its geometry column.");
    }

    private static string ReadRequiredMetadataName(SqliteDataReader reader, int ordinal, string fieldName)
    {
        if (reader.IsDBNull(ordinal))
        {
            throw new InvalidDataException($"GeoPackage metadata column '{fieldName}' cannot be NULL.");
        }

        var value = reader.GetString(ordinal);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException($"GeoPackage metadata column '{fieldName}' cannot be empty.");
        }

        return value;
    }

    private static long? ReadNullableInt64(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static int? ReadNullableInt32(SqliteDataReader reader, int ordinal)
    {
        var value = ReadNullableInt64(reader, ordinal);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value : null;
    }

    private static async Task EnsureGeoPackageMetadataRowLimitAsync(
        SqliteConnection connection,
        GeoPackageTableRowLimit limit,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT COUNT(*) FROM (SELECT 1 FROM main.{SqlIdentifier.QuoteIdentifier(limit.TableName)} LIMIT {limit.MaxRows + 1})";
        var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (count > limit.MaxRows)
        {
            throw new InvalidDataException(
                $"GeoPackage metadata table '{limit.TableName}' exceeds the maximum of {limit.MaxRows:N0} rows.");
        }
    }

    private static async Task<bool> GeoPackageSpatialRefSysTableExistsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var probe = connection.CreateCommand();
        probe.CommandText =
            "SELECT 1 FROM sqlite_master WHERE name = 'gpkg_spatial_ref_sys' LIMIT 1";
        var result = await probe.ExecuteScalarAsync(cancellationToken);
        if (result is null)
        {
            return false;
        }

        await RequireGeoPackageTableAsync(connection, "gpkg_spatial_ref_sys", cancellationToken);
        return true;
    }

    private static int? ResolveGeoPackageSrid(long? srsId, string? organization, int? organizationCoordSysId)
    {
        if (!srsId.HasValue)
        {
            return null;
        }

        // Reserved srs_ids per the GeoPackage spec: 0 (undefined geographic) and -1 (undefined
        // cartesian). Both mean "no real CRS", so they are undetected.
        if (srsId.Value is 0 or (-1))
        {
            return null;
        }

        if (organization is not null)
        {
            if (string.Equals(organization, "EPSG", StringComparison.OrdinalIgnoreCase))
            {
                return organizationCoordSysId is > 0 ? organizationCoordSysId : null;
            }

            // Known srs row, but a non-EPSG authority (e.g. 'NONE', a vendor org, or a fully
            // custom WKT-only definition). Do not guess an EPSG code — require an explicit SRID.
            return null;
        }

        // No gpkg_spatial_ref_sys row matched srs_id. Fall back to the raw value on the chance the
        // file numbers by EPSG directly (legacy/malformed writers).
        return srsId.Value is > 0 and <= int.MaxValue ? (int)srsId.Value : null;
    }
}

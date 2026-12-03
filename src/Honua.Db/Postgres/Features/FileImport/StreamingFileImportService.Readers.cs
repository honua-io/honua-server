// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Globalization;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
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
    private static readonly string[] GeoPackageTimestampFormats =
        ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK"];

    private static async IAsyncEnumerable<IFeature> ReadShapefileStreamingAsync(
        string shapefilePath,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var structure = ShapefileStructure.Validate(shapefilePath);
        var options = new ShapefileReaderOptions
        {
            GeometryBuilderMode = GeometryBuilderMode.IgnoreInvalidShapes
        };

        using var reader = Shapefile.OpenRead(shapefilePath, options);
        using var commaValues = new DbfDecimalCommaValues(Path.ChangeExtension(shapefilePath, ".dbf"), structure.Dbf);
        for (var recordIndex = 0; ReadShapefileRecord(reader, recordIndex) is { } record; recordIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.Deleted)
            {
                continue;
            }

            yield return ShapefileRecordFeature(record.Feature, recordIndex, (structure, commaValues));
            if (recordIndex % 256 == 255)
            {
                await Task.Yield();
            }
        }
    }

    private static IFeature ShapefileRecordFeature(
        IFeature feature,
        int recordIndex,
        (ShapefileStructure Structure, DbfDecimalCommaValues CommaValues) source)
    {
        if (source.CommaValues.Apply(recordIndex, feature.Attributes) is { } unreadableValue)
        {
            return new UnreadableSourceFeature(recordIndex, unreadableValue);
        }

        if (feature.Geometry is null or { IsEmpty: true } && source.Structure.RecordHasCoordinates(recordIndex))
        {
            return new UnreadableSourceFeature(recordIndex, "the shape's coordinates could not be read");
        }

        return ShapefilePolygons.Normalize(feature);
    }

    private static (bool Deleted, IFeature Feature)? ReadShapefileRecord(ShapefileReader reader, int recordIndex)
    {
        try
        {
            return reader.Read(out var deleted, out var feature) ? (deleted || feature is null, feature!) : null;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException or EndOfStreamException)
        {
            throw new InvalidDataException(
                $"The shapefile record {recordIndex + 1:N0} could not be read; the .shp or .dbf file is damaged.", ex);
        }
    }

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
        // Names come from the uploaded file; list only the ones this importer can read, which are also bounded.
        var layerNames = string.Join(", ", layers.Take(MaxListedGeoPackageLayers).Select(layer =>
                GeoPackageTableNameRegex().IsMatch(layer.TableName) ? layer.TableName : "[unsupported layer name]"))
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
        if (!GeoPackageTableNameRegex().IsMatch(layer.TableName))
        {
            throw new InvalidOperationException("GeoPackage contains table name with unsupported characters.");
        }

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
        var geometryOrdinal = reader.GetOrdinal(layer.GeometryColumn);
        var geoReader = new GeoPackageGeoReader
        {
            HandleSRID = true,
            RepairRings = true
        };

        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            NtsGeometry? geometry = null;
            if (!reader.IsDBNull(geometryOrdinal))
            {
                var blob = reader.GetFieldValue<byte[]>(geometryOrdinal);
                geometry = geoReader.Read(blob);
                if (geometry != null)
                {
                    // The blob header carries the file-local srs_id, which the spec does not
                    // require to be an EPSG code (a file may declare srs_id=1 mapping to
                    // EPSG:27700 in gpkg_spatial_ref_sys). Always stamp the resolved layer SRID
                    // over the header value so downstream per-feature SRID consumers never see
                    // the local numbering; when resolution failed (non-EPSG authority, reserved
                    // 0/-1) clear it so the caller's explicit source SRID applies instead.
                    geometry.SRID = layer.Srid ?? 0;
                }
            }

            var attributes = new AttributesTable();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                if (i == geometryOrdinal)
                {
                    continue;
                }

                var name = reader.GetName(i);
                var value = ReadGeoPackageAttribute(reader, i);
                attributes.Add(name, value);
            }

            yield return new Feature(geometry, attributes);
        }
    }

    private static object? ReadGeoPackageAttribute(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        // SQLite storage classes erase logical BOOLEAN/DATE/DATETIME distinctions.
        // Restore those values from the declared GeoPackage column type.
        return reader.GetDataTypeName(ordinal).ToUpperInvariant() switch
        {
            "BOOLEAN" => reader.GetValue(ordinal) switch
            {
                0L => false,
                1L => true,
                _ => throw new InvalidDataException($"GeoPackage BOOLEAN field '{reader.GetName(ordinal)}' must contain 0 or 1.")
            },
            "DATE" => DateOnly.TryParseExact(reader.GetString(ordinal), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)
                ? date
                : throw new InvalidDataException($"GeoPackage DATE field '{reader.GetName(ordinal)}' must contain a valid ISO date."),
            "DATETIME" => DateTimeOffset.TryParseExact(reader.GetString(ordinal), GeoPackageTimestampFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var timestamp)
                ? timestamp
                : throw new InvalidDataException($"GeoPackage DATETIME field '{reader.GetName(ordinal)}' must contain a valid timestamp."),
            _ => reader.GetValue(ordinal)
        };
    }

    private readonly record struct GeoPackageTableRowLimit(string TableName, int MaxRows);

    private static async Task<IReadOnlyList<GeoPackageLayerInfo>> GetGeoPackageLayersAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenGeoPackageReadOnlyAsync(filePath, cancellationToken);
        var hasSpatialRefSys = await ValidateGeoPackageMetadataTablesAsync(connection, cancellationToken);
        var sql = hasSpatialRefSys
            ? $"""
                SELECT DISTINCT c.table_name, g.column_name, g.srs_id,
                    (SELECT s.organization FROM main.gpkg_spatial_ref_sys s WHERE s.srs_id = g.srs_id LIMIT 1),
                    (SELECT s.organization_coordsys_id FROM main.gpkg_spatial_ref_sys s WHERE s.srs_id = g.srs_id LIMIT 1)
                FROM (SELECT DISTINCT table_name FROM main.gpkg_contents WHERE data_type = 'features' LIMIT {MaxGeoPackageLayers + 1}) c
                JOIN (SELECT DISTINCT table_name, column_name, srs_id FROM main.gpkg_geometry_columns LIMIT {MaxGeoPackageLayers + 1}) g
                    ON c.table_name = g.table_name
                ORDER BY c.table_name
                LIMIT {MaxGeoPackageLayers + 1}
                """
            : $"""
                SELECT DISTINCT c.table_name, g.column_name, g.srs_id
                FROM (SELECT DISTINCT table_name FROM main.gpkg_contents WHERE data_type = 'features' LIMIT {MaxGeoPackageLayers + 1}) c
                JOIN (SELECT DISTINCT table_name, column_name, srs_id FROM main.gpkg_geometry_columns LIMIT {MaxGeoPackageLayers + 1}) g
                    ON c.table_name = g.table_name
                ORDER BY c.table_name
                LIMIT {MaxGeoPackageLayers + 1}
                """;

        return await ReadGeoPackageLayerRowsAsync(connection, sql, cancellationToken);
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

    private static async Task<IReadOnlyList<GeoPackageLayerInfo>> ReadGeoPackageLayerRowsAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var layers = new List<GeoPackageLayerInfo>();
        var hasSrsColumns = reader.FieldCount >= 5;

        while (await reader.ReadAsync(cancellationToken))
        {
            if (layers.Count >= MaxGeoPackageLayers)
            {
                throw new InvalidDataException(
                    $"GeoPackage exceeds the maximum of {MaxGeoPackageLayers:N0} feature layers.");
            }

            var tableName = reader.GetString(0);
            var geometryColumn = reader.GetString(1);
            var srsId = reader.IsDBNull(2) ? (int?)null : reader.GetInt32(2);
            var organization = hasSrsColumns && !reader.IsDBNull(3) ? reader.GetString(3) : null;
            var organizationCoordSysId = hasSrsColumns && !reader.IsDBNull(4) ? reader.GetInt32(4) : (int?)null;
            layers.Add(new GeoPackageLayerInfo(
                tableName,
                geometryColumn,
                ResolveGeoPackageSrid(srsId, organization, organizationCoordSysId)));
        }

        return layers;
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

    private static int? ResolveGeoPackageSrid(int? srsId, string? organization, int? organizationCoordSysId)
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
        return srsId.Value > 0 ? srsId.Value : null;
    }
}

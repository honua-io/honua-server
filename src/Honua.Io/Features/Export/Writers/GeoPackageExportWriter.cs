// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.FeatureExport;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Internal;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Queries.Filters;
using Honua.Core.Features.Shared.Models;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;
using InfrastructureGeometryService = Honua.Infrastructure.Services.GeometryService;
using WkbReader = NetTopologySuite.IO.WKBReader;

namespace Honua.Io.Export.Writers;

internal static class GeoPackageExportWriter
{
    private const int BatchSize = 1000;
    private const string TableName = "features";

    public static async Task<GeoPackageWriteResult> WriteAsync(
        string gpkgPath,
        IAsyncEnumerable<Feature> features,
        ExportField[] fields,
        ExportGeometryType geometryType,
        int srid,
        string? srsName,
        string? srsWkt,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = gpkgPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // Set GeoPackage application ID (magic bytes)
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA application_id = 0x47504B47;"; // 'GPKG'
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA user_version = 10200;"; // GeoPackage 1.2.0 (OGC 12-128r16)
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await CreateMetadataTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        await InsertSpatialRefAsync(connection, srid, srsName, srsWkt, cancellationToken).ConfigureAwait(false);
        await InsertSpatialRefAsync(connection, 4326, "EPSG:4326", WellKnownCrsWkt.Epsg4326, cancellationToken).ConfigureAwait(false);
        var usedNames = fields.Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var idColumn = ColumnNameReservation.Reserve("fid", usedNames);
        var geometryColumn = ColumnNameReservation.Reserve("geom", usedNames);
        await CreateFeatureTableAsync(connection, fields, geometryType, idColumn, geometryColumn, cancellationToken).ConfigureAwait(false);
        await RegisterContentsAsync(connection, srid, cancellationToken).ConfigureAwait(false);

        var insertSummary = await InsertFeaturesAsync(connection, features, fields, srid, geometryColumn, cancellationToken)
            .ConfigureAwait(false);
        await RegisterGeometryColumnAsync(connection, geometryType, srid, geometryColumn, insertSummary.Dimensions, cancellationToken).ConfigureAwait(false);

        return new GeoPackageWriteResult(insertSummary.TotalInserted, insertSummary.OutOfRange);
    }

    private static async Task CreateMetadataTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS gpkg_spatial_ref_sys (
                srs_name TEXT NOT NULL,
                srs_id INTEGER NOT NULL PRIMARY KEY,
                organization TEXT NOT NULL,
                organization_coordsys_id INTEGER NOT NULL,
                definition TEXT NOT NULL,
                description TEXT
            );

            CREATE TABLE IF NOT EXISTS gpkg_contents (
                table_name TEXT NOT NULL PRIMARY KEY,
                data_type TEXT NOT NULL,
                identifier TEXT UNIQUE,
                description TEXT DEFAULT '',
                last_change DATETIME NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
                min_x DOUBLE,
                min_y DOUBLE,
                max_x DOUBLE,
                max_y DOUBLE,
                srs_id INTEGER,
                CONSTRAINT fk_gc_r_srs_id FOREIGN KEY (srs_id) REFERENCES gpkg_spatial_ref_sys(srs_id)
            );

            CREATE TABLE IF NOT EXISTS gpkg_geometry_columns (
                table_name TEXT NOT NULL,
                column_name TEXT NOT NULL,
                geometry_type_name TEXT NOT NULL,
                srs_id INTEGER NOT NULL,
                z TINYINT NOT NULL,
                m TINYINT NOT NULL,
                CONSTRAINT pk_geom_cols PRIMARY KEY (table_name, column_name),
                CONSTRAINT fk_gc_tn FOREIGN KEY (table_name) REFERENCES gpkg_contents(table_name),
                CONSTRAINT fk_gc_srs FOREIGN KEY (srs_id) REFERENCES gpkg_spatial_ref_sys(srs_id)
            );

            INSERT OR IGNORE INTO gpkg_spatial_ref_sys (srs_name, srs_id, organization, organization_coordsys_id, definition)
            VALUES ('Undefined cartesian SRS', -1, 'NONE', -1, 'undefined');

            INSERT OR IGNORE INTO gpkg_spatial_ref_sys (srs_name, srs_id, organization, organization_coordsys_id, definition)
            VALUES ('Undefined geographic SRS', 0, 'NONE', 0, 'undefined');
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task InsertSpatialRefAsync(
        SqliteConnection connection, int srid, string? srsName, string? srsWkt, CancellationToken ct)
    {
        var (organization, coordsysId) = ResolveSrsAuthority(srid, srsName);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO gpkg_spatial_ref_sys (srs_name, srs_id, organization, organization_coordsys_id, definition)
            VALUES ($name, $srid, $org, $orgCoordsysId, $definition);
            """;
        cmd.Parameters.AddWithValue("$name", srsName ?? $"EPSG:{srid}");
        cmd.Parameters.AddWithValue("$srid", srid);
        cmd.Parameters.AddWithValue("$org", organization);
        cmd.Parameters.AddWithValue("$orgCoordsysId", coordsysId);
        cmd.Parameters.AddWithValue("$definition", srsWkt ?? (srid == 4326 ? WellKnownCrsWkt.Epsg4326 : "undefined"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // Parses "AUTHORITY:CODE" forms (e.g. "EPSG:4326", "ESRI:102100") to populate
    // gpkg_spatial_ref_sys.organization and organization_coordsys_id per OGC 12-128r16 §1.1.2.
    // Falls back to EPSG with srs_id when the name is absent or unparseable.
    private static (string Organization, int CoordsysId) ResolveSrsAuthority(int srid, string? srsName)
    {
        if (!string.IsNullOrWhiteSpace(srsName))
        {
            var colonIndex = srsName.IndexOf(':');
            if (colonIndex > 0 && colonIndex < srsName.Length - 1)
            {
                var authority = srsName[..colonIndex].Trim();
                var codeText = srsName[(colonIndex + 1)..].Trim();
                if (authority.Length > 0
                    && int.TryParse(codeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
                {
                    return (authority.ToUpperInvariant(), code);
                }
            }
        }

        return ("EPSG", srid);
    }

    private static async Task CreateFeatureTableAsync(
        SqliteConnection connection, ExportField[] fields, ExportGeometryType geometryType,
        string idColumn, string geometryColumn, CancellationToken ct)
    {
        var columns = new List<string>
        {
            $"{SqlIdentifier.QuoteIdentifier(idColumn)} INTEGER PRIMARY KEY AUTOINCREMENT",
            $"{SqlIdentifier.QuoteIdentifier(geometryColumn)} {MapGpkgGeometryType(geometryType)}"
        };

        foreach (var field in fields)
        {
            var sqliteType = MapSqliteType(field.Type);
            var nullable = field.Nullable ? "" : " NOT NULL";
            columns.Add($"{SqlIdentifier.QuoteIdentifier(field.Name)} {sqliteType}{nullable}");
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"CREATE TABLE \"{TableName}\" ({string.Join(", ", columns)});";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task RegisterContentsAsync(SqliteConnection connection, int srid, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO gpkg_contents (table_name, data_type, identifier, srs_id)
            VALUES ($table, 'features', $table, $srid);
            """;
        cmd.Parameters.AddWithValue("$table", TableName);
        cmd.Parameters.AddWithValue("$srid", srid);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task RegisterGeometryColumnAsync(
        SqliteConnection connection, ExportGeometryType geometryType, int srid, string geometryColumn, GeometryDimensionMetadata dimensions, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO gpkg_geometry_columns (table_name, column_name, geometry_type_name, srs_id, z, m)
            VALUES ($table, $geometryColumn, $geomType, $srid, $z, $m);
            """;
        cmd.Parameters.AddWithValue("$table", TableName);
        cmd.Parameters.AddWithValue("$geometryColumn", geometryColumn);
        cmd.Parameters.AddWithValue("$geomType", MapGpkgGeometryType(geometryType));
        cmd.Parameters.AddWithValue("$srid", srid);
        cmd.Parameters.AddWithValue("$z", dimensions.Z);
        cmd.Parameters.AddWithValue("$m", dimensions.M);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<FeatureInsertSummary> InsertFeaturesAsync(
        SqliteConnection connection,
        IAsyncEnumerable<Feature> features,
        ExportField[] fields,
        int srid,
        string geometryColumn,
        CancellationToken ct)
    {
        var totalInserted = 0;
        var batchCount = 0;
        var anyGeometry = false;
        var anyGeometryHasZ = false;
        var anyGeometryHasM = false;
        var anyGeometryWithoutZ = false;
        var anyGeometryWithoutM = false;
        var wkbReader = new WkbReader();
        var outOfRange = new OutOfRangeTemporalValues();

        // Build parameterized INSERT statement
        var fieldNames = new List<string> { SqlIdentifier.QuoteIdentifier(geometryColumn) };
        var paramNames = new List<string> { "$geom" };
        for (var i = 0; i < fields.Length; i++)
        {
            fieldNames.Add(SqlIdentifier.QuoteIdentifier(fields[i].Name));
            paramNames.Add($"$f{i}");
        }

        var insertSql = $"INSERT INTO \"{TableName}\" ({string.Join(", ", fieldNames)}) VALUES ({string.Join(", ", paramNames)});";

        // Not a `using` declaration: the loop below commits and reassigns `transaction` to a
        // fresh instance every BatchSize rows, disposing the prior one explicitly. The final
        // `finally` disposes whichever transaction is current on exit (normal or exceptional).
        SqliteTransaction? transaction = null;

        // Create command once and reuse across all rows
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = insertSql;
        var geomParam = cmd.Parameters.Add("$geom", SqliteType.Blob);
        var fieldParams = new SqliteParameter[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            fieldParams[i] = cmd.Parameters.Add($"$f{i}", MapSqliteParamType(fields[i].Type));
        }

        try
        {
            transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            cmd.Transaction = transaction;

            await foreach (var feature in features.WithCancellation(ct).ConfigureAwait(false))
            {
                var isEmptyGeometry = false;
                if (feature.Geometry is { Length: > 0 } geometryWkb &&
                    TryDetectGeometryDimensions(wkbReader, geometryWkb) is { } dimensions)
                {
                    anyGeometry = true;
                    anyGeometryHasZ |= dimensions.HasFlag(GeometryDimensions.HasZ);
                    anyGeometryHasM |= dimensions.HasFlag(GeometryDimensions.HasM);
                    anyGeometryWithoutZ |= !dimensions.HasFlag(GeometryDimensions.HasZ);
                    anyGeometryWithoutM |= !dimensions.HasFlag(GeometryDimensions.HasM);
                    isEmptyGeometry = dimensions.HasFlag(GeometryDimensions.Empty);
                }

                // Geometry as GeoPackage binary
                geomParam.Value = feature.Geometry is { Length: > 0 }
                    ? ToGpkgBinary(feature.Geometry, srid, isEmptyGeometry ? GpkgEmptyFlag : GpkgStandardFlag)
                    : DBNull.Value;

                for (var i = 0; i < fields.Length; i++)
                {
                    feature.Attributes.TryGetValue(fields[i].Name, out var value);
                    fieldParams[i].Value = NormalizeSqliteValue(value, fields[i], outOfRange);
                }

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                totalInserted++;
                batchCount++;

                if (batchCount >= BatchSize)
                {
                    ct.ThrowIfCancellationRequested();
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    DeferredDisposal.Dispose(transaction);
                    transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
                    cmd.Transaction = transaction;
                    batchCount = 0;
                }
            }

            if (batchCount > 0)
            {
                // Surface cancellation *before* attempting the final commit so we do
                // not persist a partial batch whose in-flight features may have been
                // truncated by the async source.
                ct.ThrowIfCancellationRequested();
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            DeferredDisposal.Dispose(transaction);
        }

        return new FeatureInsertSummary(
            totalInserted,
            new GeometryDimensionMetadata(
                DetermineDimensionRequirement(anyGeometry, anyGeometryHasZ, anyGeometryWithoutZ),
                DetermineDimensionRequirement(anyGeometry, anyGeometryHasM, anyGeometryWithoutM)),
            outOfRange);
    }

    private static SqliteType MapSqliteParamType(ExportFieldType fieldType) => fieldType switch
    {
        ExportFieldType.Integer or ExportFieldType.BigInteger or ExportFieldType.Boolean => SqliteType.Integer,
        ExportFieldType.Double or ExportFieldType.Float => SqliteType.Real,
        ExportFieldType.Binary => SqliteType.Blob,
        _ => SqliteType.Text
    };

    private const byte GpkgStandardFlag = 0x01; // little-endian, no envelope
    private const byte GpkgEmptyFlag = 0x11;    // little-endian, empty geometry, no envelope

    // GeoPackage geometry is a standard binary header plus WKB, per OGC 12-128r16 section 6.2.3.
    private static byte[] ToGpkgBinary(byte[] wkb, int srid, byte flags)
    {
        var standardWkb = WkbSridNormalizer.RemoveEmbeddedSrid(wkb);
        // GeoPackage binary header: GP (2 bytes) + version (1) + flags (1) + srs_id (4) + optional envelope + WKB
        // Minimal header with no envelope: 8 bytes
        var result = new byte[8 + standardWkb.Length];
        result[0] = 0x47; // 'G'
        result[1] = 0x50; // 'P'
        result[2] = 0;    // version
        result[3] = flags;

        // SRS ID as little-endian int32
        result[4] = (byte)(srid & 0xFF);
        result[5] = (byte)((srid >> 8) & 0xFF);
        result[6] = (byte)((srid >> 16) & 0xFF);
        result[7] = (byte)((srid >> 24) & 0xFF);

        Buffer.BlockCopy(standardWkb, 0, result, 8, standardWkb.Length);
        return result;
    }

    private static string MapGpkgGeometryType(ExportGeometryType geometryType) => geometryType switch
    {
        ExportGeometryType.Point => "POINT",
        ExportGeometryType.MultiPoint => "MULTIPOINT",
        ExportGeometryType.LineString => "LINESTRING",
        ExportGeometryType.MultiLineString => "MULTILINESTRING",
        ExportGeometryType.Polygon => "POLYGON",
        ExportGeometryType.MultiPolygon => "MULTIPOLYGON",
        ExportGeometryType.GeometryCollection => "GEOMETRY",
        ExportGeometryType.Mixed => "GEOMETRY",
        ExportGeometryType.None => "GEOMETRY",
        _ => "GEOMETRY"
    };

    private static string MapSqliteType(ExportFieldType fieldType) => fieldType switch
    {
        ExportFieldType.Integer => "INTEGER",
        ExportFieldType.BigInteger => "INTEGER",
        ExportFieldType.Double or ExportFieldType.Float => "REAL",
        ExportFieldType.Boolean => "BOOLEAN",
        ExportFieldType.DateTime => "DATETIME",
        ExportFieldType.Date => "DATE",
        ExportFieldType.Time => "TEXT",
        ExportFieldType.Binary => "BLOB",
        _ => "TEXT"
    };

    private static object NormalizeSqliteValue(object? value, ExportField field, OutOfRangeTemporalValues outOfRange)
    {
        var fieldType = field.Type;
        if (value is JsonElement element)
            value = NormalizeJsonValue(element, fieldType);

        if (value is null or DBNull)
            return DBNull.Value;

        return fieldType switch
        {
            ExportFieldType.Boolean when value is bool b => b ? 1 : 0,
            // SQLite REAL columns cannot store IEEE NaN; match sqlite3_bind_double by writing NULL.
            _ when value is double number && double.IsNaN(number) => DBNull.Value,
            _ when value is float number && float.IsNaN(number) => DBNull.Value,
            // An exact decimal arrives as canonical text; REAL columns store the double.
            ExportFieldType.Double when value is string text && ExactAttributeValues.ToFiniteDouble(text) is { } number => number,
            // A date outside the range a GeoPackage date can carry (infinity, year 10000, BC) keeps the database's text.
            ExportFieldType.DateTime => FormatDateTime(value) ?? OutOfRangeText(value, field, outOfRange),
            ExportFieldType.Date => FormatDate(value) ?? OutOfRangeText(value, field, outOfRange),
            ExportFieldType.Time when value is TimeSpan ts => ts.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture),
            _ when value is string text => OutputText.ForText(text),
            _ => value
        };
    }

    private static string OutOfRangeText(object value, ExportField field, OutOfRangeTemporalValues outOfRange)
    {
        outOfRange.Record(field.Name);
        return OutputText.ForText(Convert.ToString(value, CultureInfo.InvariantCulture)!);
    }

    private static object? NormalizeJsonValue(JsonElement element, ExportFieldType fieldType) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String when fieldType == ExportFieldType.Binary => DecodeBinary(element),
        _ when fieldType == ExportFieldType.Json => element.GetRawText(),
        JsonValueKind.Object or JsonValueKind.Array => element.GetRawText(),
        _ => JsonElementConverter.ConvertToScalar(element)
    };

    // A string that is not base64 stays text, as a plain string in a binary field does.
    private static object? DecodeBinary(JsonElement element) =>
        element.TryGetBytesFromBase64(out var bytes) ? bytes : element.GetString();

    private static string? FormatDate(object value)
    {
        DateOnly? date = value switch
        {
            DateOnly day => day,
            DateTime timestamp => DateOnly.FromDateTime(timestamp),
            DateTimeOffset timestamp => DateOnly.FromDateTime(timestamp.DateTime),
            _ when IsEpochValue(value) => DateOnly.FromDateTime(EpochToUtc(value)),
            string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var timestamp) => DateOnly.FromDateTime(timestamp.DateTime),
            _ => null
        };
        return date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string? FormatDateTime(object value)
    {
        DateTime? utc = value switch
        {
            DateTimeOffset dto => dto.UtcDateTime,
            _ when IsEpochValue(value) => EpochToUtc(value),
            DateTime dt => dt.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : dt.ToUniversalTime(),
            string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) => parsed.UtcDateTime,
            _ => null
        };

        // DateTime's UTC round-trip format emits Z and retains fractional precision.
        return utc?.ToString("O", CultureInfo.InvariantCulture);
    }

    private static bool IsEpochValue(object value) => value is
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static DateTime EpochToUtc(object value)
    {
        try
        {
            // Retain sub-millisecond precision instead of rounding numeric edits to Int64 milliseconds.
            var milliseconds = value switch
            {
                double number => decimal.Parse(number.ToString("R", CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture),
                float number => decimal.Parse(number.ToString("R", CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture),
                _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture)
            };
            var ticks = milliseconds * TimeSpan.TicksPerMillisecond;
            if (ticks != decimal.Truncate(ticks))
                throw new InvalidDataException("GeoPackage epoch timestamps exceed supported tick precision.");
            return DateTime.UnixEpoch.AddTicks(checked((long)ticks));
        }
        catch (Exception exception) when (exception is OverflowException or FormatException or ArgumentOutOfRangeException)
        {
            throw new InvalidDataException("GeoPackage epoch timestamps must contain a finite value within the supported date range.", exception);
        }
    }

    [Flags]
    private enum GeometryDimensions
    {
        None = 0,
        HasZ = 1 << 0,
        HasM = 1 << 1,
        Empty = 1 << 2
    }

    private static GeometryDimensions? TryDetectGeometryDimensions(WkbReader reader, byte[] wkb)
    {
        try
        {
            var geometry = reader.Read(wkb);
            var (hasZ, hasM) = InfrastructureGeometryService.DetectZMFromGeometry(geometry);
            var dimensions = GeometryDimensions.None;
            if (hasZ)
            {
                dimensions |= GeometryDimensions.HasZ;
            }

            if (hasM)
            {
                dimensions |= GeometryDimensions.HasM;
            }

            if (geometry.IsEmpty)
            {
                dimensions |= GeometryDimensions.Empty;
            }

            return dimensions;
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Best-effort, per-feature probe over a potentially large feature stream: this only
            // feeds the aggregate has-Z/has-M metadata flags written to the GeoPackage header,
            // not the feature's own geometry write (ToGpkgBinary always writes the raw WKB
            // unconditionally). No ILogger is threaded through this static writer, and logging
            // per-feature here would be noisy for what is, at worst, an imprecise dimension flag.
            return null;
        }
    }

    private static byte DetermineDimensionRequirement(bool anyGeometry, bool anyHasDimension, bool anyWithoutDimension)
    {
        if (!anyGeometry || !anyHasDimension)
        {
            return 0;
        }

        return anyWithoutDimension ? (byte)2 : (byte)1;
    }

    private readonly record struct FeatureInsertSummary(
        int TotalInserted, GeometryDimensionMetadata Dimensions, OutOfRangeTemporalValues OutOfRange);

    private readonly record struct GeometryDimensionMetadata(byte Z, byte M);
}

internal sealed record GeoPackageWriteResult(int WrittenCount, OutOfRangeTemporalValues OutOfRange);

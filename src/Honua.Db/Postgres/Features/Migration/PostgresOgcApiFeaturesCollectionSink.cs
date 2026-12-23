// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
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

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class PostgresOgcApiFeaturesCollectionSink : IOgcApiFeaturesCollectionSink
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<PostgresOgcApiFeaturesCollectionSink> _logger;
    private readonly PostgresSchemaConfiguration _schemaConfiguration;

    public PostgresOgcApiFeaturesCollectionSink(
        NpgsqlDataSource dataSource,
        ILogger<PostgresOgcApiFeaturesCollectionSink> logger,
        PostgresSchemaConfiguration? schemaConfiguration = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _schemaConfiguration = schemaConfiguration ?? new PostgresSchemaConfiguration(
            PostgresSchemaConfiguration.DefaultMetadataSchema,
            PostgresSchemaConfiguration.DefaultDataSchema,
            [PostgresSchemaConfiguration.DefaultDataSchema, "public"]);
    }

    public async Task EnsureTargetAsync(OgcApiFeaturesSinkTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var schemaName = CanonicalTargetSchema(target.Schema);
        AssertSafeIdentifier(target.Table, nameof(target.Table));

        var schema = SqlIdentifier.QuoteIdentifier(schemaName);
        var table = SqlIdentifier.QuoteIdentifier(target.Table);
        var sridLiteral = target.Srid.ToString(CultureInfo.InvariantCulture);
        var sql = BuildEnsureTargetSql(schemaName, target.Table);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var physicalTable = target.Table;
        var existed = await ImportTableOwnership.ExistsAsync(connection, schemaName, physicalTable, cancellationToken).ConfigureAwait(false);
        if (existed)
        {
            await ImportTableOwnership.AssertExistingOwnedAsync(connection, schemaName, physicalTable, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // A racing creator must fail CREATE, never silently acquire our marker.
            sql = sql.Replace($"CREATE TABLE IF NOT EXISTS {schema}.{table}", $"CREATE TABLE {schema}.{table}", StringComparison.Ordinal);
            sql += ImportTableOwnership.MarkSql(schemaName, physicalTable);
        }
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);

        var targetLabel = string.Concat(schemaName, ".", target.Table);
        Log.TargetEnsured(_logger, target.CollectionId, targetLabel, sridLiteral);
    }

    public async Task<int> WriteFeaturesAsync(
        OgcApiFeaturesSinkTarget target,
        IReadOnlyList<OgcApiFeaturesSinkFeature> features,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(features);
        var schemaName = CanonicalTargetSchema(target.Schema);
        AssertSafeIdentifier(target.Table, nameof(target.Table));

        if (features.Count == 0)
        {
            return 0;
        }

        var schema = SqlIdentifier.QuoteIdentifier(schemaName);
        var table = SqlIdentifier.QuoteIdentifier(target.Table);
        var sridLiteral = target.Srid.ToString(CultureInfo.InvariantCulture);

        var sql = $"""
            INSERT INTO {schema}.{table} (source_feature_id, properties, geometry, imported_at)
            VALUES (
                @sourceId,
                @properties::jsonb,
                CASE WHEN @geometry IS NULL THEN NULL
                     ELSE ST_SetSRID(ST_GeomFromGeoJSON(@geometry), {sridLiteral})
                END,
                now()
            )
            ON CONFLICT (source_feature_id) DO UPDATE SET
                properties = EXCLUDED.properties,
                geometry = EXCLUDED.geometry,
                imported_at = EXCLUDED.imported_at;
            """;

        var written = 0;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var feature in features)
            {
                if (string.IsNullOrWhiteSpace(feature.SourceFeatureId))
                {
                    continue;
                }

                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.Add(new NpgsqlParameter("@sourceId", NpgsqlDbType.Text) { Value = feature.SourceFeatureId });
                command.Parameters.Add(new NpgsqlParameter("@properties", NpgsqlDbType.Text)
                {
                    Value = string.IsNullOrWhiteSpace(feature.PropertiesJson) ? "{}" : feature.PropertiesJson
                });
                command.Parameters.Add(new NpgsqlParameter("@geometry", NpgsqlDbType.Text)
                {
                    Value = (object?)feature.GeoJsonGeometry ?? DBNull.Value
                });

                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                written++;
            }

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }

        var targetLabel = string.Concat(schemaName, ".", target.Table);
        Log.FeaturesWritten(_logger, target.CollectionId, targetLabel, written);
        return written;
    }

    public async Task<string?> GetLastScopeSignatureAsync(
        OgcApiFeaturesSinkTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var schemaName = CanonicalTargetSchema(target.Schema);
        AssertSafeIdentifier(target.Table, nameof(target.Table));

        var schema = SqlIdentifier.QuoteIdentifier(schemaName);

        var sql = $"""
            SELECT scope_signature
              FROM {schema}.ogc_api_features_import_scopes
             WHERE table_name = @tableName
             LIMIT 1;
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("@tableName", NpgsqlDbType.Text) { Value = target.Table });

        try
        {
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result is string text ? text : null;
        }
        catch (PostgresException ex) when (ex.SqlState == "42P01")
        {
            // Scope table not provisioned yet (e.g. legacy target); treat as no prior run.
            return null;
        }
    }

    public async Task RecordScopeSignatureAsync(
        OgcApiFeaturesSinkTarget target,
        string scopeSignature,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(scopeSignature);
        var schemaName = CanonicalTargetSchema(target.Schema);
        AssertSafeIdentifier(target.Table, nameof(target.Table));

        var schema = SqlIdentifier.QuoteIdentifier(schemaName);

        var sql = $"""
            INSERT INTO {schema}.ogc_api_features_import_scopes (table_name, collection_id, scope_signature, recorded_at)
            VALUES (@tableName, @collectionId, @scopeSignature, now())
            ON CONFLICT (table_name) DO UPDATE SET
                collection_id = EXCLUDED.collection_id,
                scope_signature = EXCLUDED.scope_signature,
                recorded_at = EXCLUDED.recorded_at
            WHERE ({schema}.ogc_api_features_import_scopes.scope_signature LIKE 's=%'
                   AND EXCLUDED.scope_signature LIKE 's=%'
                   AND split_part({schema}.ogc_api_features_import_scopes.scope_signature, '|', 1)
                       = split_part(EXCLUDED.scope_signature, '|', 1))
               OR ({schema}.ogc_api_features_import_scopes.scope_signature NOT LIKE 's=%'
                   AND {schema}.ogc_api_features_import_scopes.collection_id = EXCLUDED.collection_id)
               OR EXCLUDED.scope_signature NOT LIKE 's=%';
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("@tableName", NpgsqlDbType.Text) { Value = target.Table });
        command.Parameters.Add(new NpgsqlParameter("@collectionId", NpgsqlDbType.Text) { Value = target.CollectionId });
        command.Parameters.Add(new NpgsqlParameter("@scopeSignature", NpgsqlDbType.Text) { Value = scopeSignature });

        var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (updated == 0)
        {
            throw new OgcApiFeaturesTargetSourceConflictException(schemaName, target.Table);
        }
    }

    public async Task<IReadOnlyList<OgcApiFeaturesSinkColumn>> GetTargetColumnsAsync(
        OgcApiFeaturesSinkTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var schemaName = CanonicalTargetSchema(target.Schema);
        AssertSafeIdentifier(target.Table, nameof(target.Table));

        const string sql = """
            SELECT column_name,
                   COALESCE(udt_name, data_type) AS data_type,
                   character_maximum_length,
                   is_nullable
              FROM information_schema.columns
             WHERE table_schema = @schema
               AND lower(table_name) = lower(@table)
             ORDER BY ordinal_position;
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("@schema", NpgsqlDbType.Text) { Value = schemaName });
        command.Parameters.Add(new NpgsqlParameter("@table", NpgsqlDbType.Text) { Value = target.Table });

        var columns = new List<OgcApiFeaturesSinkColumn>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var name = reader.GetString(0);
                var dataType = reader.IsDBNull(1) ? "unknown" : reader.GetString(1);
                int? maxLength = reader.IsDBNull(2) ? null : Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture);
                var nullable = !reader.IsDBNull(3) &&
                    string.Equals(reader.GetString(3), "YES", StringComparison.OrdinalIgnoreCase);

                var canonical = NormalizeDataType(dataType, maxLength);
                columns.Add(new OgcApiFeaturesSinkColumn
                {
                    Name = name,
                    DataType = canonical,
                    IsNullable = nullable
                });
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "42P01")
        {
            // Target table not yet provisioned (race with EnsureTargetAsync); fall back to empty.
            return [];
        }

        return columns;
    }

    private static string NormalizeDataType(string udtOrType, int? maxLength)
    {
        var lower = udtOrType.ToLowerInvariant();
        return lower switch
        {
            "varchar" or "character varying" when maxLength is > 0 =>
                string.Create(CultureInfo.InvariantCulture, $"varchar({maxLength.Value})"),
            "bpchar" or "character" when maxLength is > 0 =>
                string.Create(CultureInfo.InvariantCulture, $"char({maxLength.Value})"),
            "int2" => "smallint",
            "int4" => "integer",
            "int8" => "bigint",
            "float4" => "real",
            "float8" => "double precision",
            "bool" => "boolean",
            _ => lower
        };
    }

    internal static string BuildEnsureTargetSql(string schemaName, string tableName)
    {
        var schema = SqlIdentifier.QuoteIdentifier(schemaName);
        var table = SqlIdentifier.QuoteIdentifier(tableName);
        var geometryIndex = SqlIdentifier.QuoteIdentifier(BuildGeometryIndexName(tableName));

        return $$"""
            CREATE SCHEMA IF NOT EXISTS {{schema}};
            CREATE TABLE IF NOT EXISTS {{schema}}.{{table}} (
                source_feature_id text PRIMARY KEY,
                properties jsonb NOT NULL DEFAULT '{}'::jsonb,
                geometry geometry,
                imported_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS {{schema}}.ogc_api_features_import_scopes (
                table_name text PRIMARY KEY,
                collection_id text NOT NULL,
                scope_signature text NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS {{geometryIndex}} ON {{schema}}.{{table}} USING GIST (geometry);
            """;
    }

    internal static string BuildGeometryIndexName(string tableName)
    {
        const string suffix = "_geometry_gix";
        const int maxPostgresIdentifierLength = 63;
        var baseName = tableName.ToLowerInvariant();
        if (baseName.Length + suffix.Length <= maxPostgresIdentifierLength)
        {
            return baseName + suffix;
        }

        // Preserve a deterministic 8-hex-char SHA-256 suffix so long table names stay within
        // PostgreSQL's 63-byte NAMEDATALEN without silently truncating and colliding on re-runs.
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(tableName));
        var hash = Convert.ToHexStringLower(hashBytes.AsSpan(0, 4));
        var prefixLength = maxPostgresIdentifierLength - suffix.Length - hash.Length - 1;
        return string.Concat(baseName.AsSpan(0, prefixLength), "_", hash, suffix);
    }

    private string CanonicalTargetSchema(string schema)
    {
        AssertSafeIdentifier(schema, nameof(schema));
        return _schemaConfiguration.EnsureImportTargetSchemaAllowed(schema, nameof(schema));
    }

    private static void AssertSafeIdentifier(string candidate, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            throw new ArgumentException("Identifier must be non-empty.", parameterName);
        }

        foreach (var ch in candidate)
        {
            if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')
            {
                continue;
            }

            throw new ArgumentException(
                $"Identifier '{candidate}' contains an unsafe character. Only letters, digits, and underscores are permitted.",
                parameterName);
        }

        // PostgreSQL silently truncates identifiers longer than NAMEDATALEN (63 bytes by default);
        // we do not reject them here because operator-supplied schemas may legitimately be longer
        // (e.g. test fixture schemas) and the database is the authoritative truncation point.
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 21201,
            Level = LogLevel.Debug,
            Message = "Ensured OGC API Features sink target {Target} for collection {CollectionId} with SRID {Srid}.")]
        public static partial void TargetEnsured(ILogger logger, string collectionId, string target, string srid);

        [LoggerMessage(
            EventId = 21202,
            Level = LogLevel.Information,
            Message = "Wrote {FeatureCount} OGC API Features rows to {Target} for collection {CollectionId}.")]
        public static partial void FeaturesWritten(ILogger logger, string collectionId, string target, int featureCount);
    }
}

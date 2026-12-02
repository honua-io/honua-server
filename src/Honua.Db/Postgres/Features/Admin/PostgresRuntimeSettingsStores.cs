// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed class PostgresRuntimeCorsSettingsStore : IRuntimeCorsSettingsStore
{
    private const string DefaultRowId = "default";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);

    private readonly NpgsqlDataSource _dataSource;
    private readonly string _table;
    private volatile bool _tableEnsured;
    private volatile CacheEntry? _cache;

    public PostgresRuntimeCorsSettingsStore(NpgsqlDataSource dataSource, string? schemaName = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
        _table = SchemaSearchPath.QualifyTable("runtime_cors_settings", schemaName);
    }

    public RuntimeCorsSettingsRecord? GetCached()
    {
        var entry = _cache;
        return entry is not null && DateTimeOffset.UtcNow - entry.LoadedAt <= CacheTtl
            ? entry.Value
            : entry?.Value;
    }

    public async Task<RuntimeCorsSettingsRecord?> GetAsync(CancellationToken cancellationToken = default)
    {
        var existing = _cache;
        if (existing is not null && DateTimeOffset.UtcNow - existing.LoadedAt <= CacheTtl)
        {
            return existing.Value;
        }

        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var sql = $"""
                SELECT allowed_origins, allow_credentials, preflight_max_age_minutes, updated_at, updated_by
                FROM {_table}
                WHERE id = @id
                LIMIT 1
                """;
            await using var cmd = new NpgsqlCommand(sql, connection);
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Varchar, DefaultRowId);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                _cache = new CacheEntry(null, DateTimeOffset.UtcNow);
                return null;
            }

            var record = new RuntimeCorsSettingsRecord(
                AllowedOrigins: reader.IsDBNull(0) ? [] : reader.GetFieldValue<string[]>(0),
                AllowCredentials: reader.GetBoolean(1),
                PreflightMaxAgeMinutes: reader.GetInt32(2),
                UpdatedAt: reader.GetFieldValue<DateTimeOffset>(3),
                UpdatedBy: reader.IsDBNull(4) ? null : reader.GetString(4));

            _cache = new CacheEntry(record, DateTimeOffset.UtcNow);
            return record;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            _cache = new CacheEntry(null, DateTimeOffset.UtcNow);
            return null;
        }
    }

    public async Task<RuntimeCorsSettingsRecord> SaveAsync(
        IReadOnlyList<string> allowedOrigins,
        bool allowCredentials,
        int preflightMaxAgeMinutes,
        string? updatedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(allowedOrigins);

        var normalized = allowedOrigins.ToArray();
        var now = DateTimeOffset.UtcNow;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await EnsureTableAsync(connection, cancellationToken).ConfigureAwait(false);

        var sql = $"""
            INSERT INTO {_table} (id, allowed_origins, allow_credentials, preflight_max_age_minutes, updated_at, updated_by)
            VALUES (@id, @allowed_origins, @allow_credentials, @preflight_max_age_minutes, @updated_at, @updated_by)
            ON CONFLICT (id) DO UPDATE SET
                allowed_origins = EXCLUDED.allowed_origins,
                allow_credentials = EXCLUDED.allow_credentials,
                preflight_max_age_minutes = EXCLUDED.preflight_max_age_minutes,
                updated_at = EXCLUDED.updated_at,
                updated_by = EXCLUDED.updated_by
            """;

        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Varchar, DefaultRowId);
        cmd.Parameters.AddWithValue("allowed_origins", NpgsqlDbType.Array | NpgsqlDbType.Text, normalized);
        cmd.Parameters.AddWithValue("allow_credentials", NpgsqlDbType.Boolean, allowCredentials);
        cmd.Parameters.AddWithValue("preflight_max_age_minutes", NpgsqlDbType.Integer, preflightMaxAgeMinutes);
        cmd.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, now);
        cmd.Parameters.AddWithValue("updated_by", NpgsqlDbType.Varchar, (object?)updatedBy ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var record = new RuntimeCorsSettingsRecord(
            normalized,
            allowCredentials,
            preflightMaxAgeMinutes,
            now,
            updatedBy);
        _cache = new CacheEntry(record, now);
        return record;
    }

    private async Task EnsureTableAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (_tableEnsured)
        {
            return;
        }

        var sql = $"""
            CREATE TABLE IF NOT EXISTS {_table} (
                id                        VARCHAR(64)  PRIMARY KEY,
                allowed_origins           TEXT[]       NOT NULL DEFAULT ARRAY[]::TEXT[],
                allow_credentials         BOOLEAN      NOT NULL DEFAULT FALSE,
                preflight_max_age_minutes INTEGER      NOT NULL DEFAULT 10,
                updated_at                TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
                updated_by                VARCHAR(256)
            )
            """;
        await using var cmd = new NpgsqlCommand(sql, connection);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _tableEnsured = true;
    }

    private sealed record CacheEntry(RuntimeCorsSettingsRecord? Value, DateTimeOffset LoadedAt);
}

internal sealed class PostgresRuntimeServerSettingsStore : IRuntimeServerSettingsStore
{
    private const string DefaultRowId = "default";

    private readonly NpgsqlDataSource _dataSource;
    private readonly string _table;
    private volatile bool _tableEnsured;

    public PostgresRuntimeServerSettingsStore(NpgsqlDataSource dataSource, string? schemaName = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
        _table = SchemaSearchPath.QualifyTable("runtime_server_settings", schemaName);
    }

    public async Task<RuntimeServerSettingsRecord?> GetAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var sql = $"""
                SELECT public_catalog_enabled, default_max_record_count, default_basemap_url, mapbox_token, updated_at, updated_by
                FROM {_table}
                WHERE id = @id
                LIMIT 1
                """;
            await using var cmd = new NpgsqlCommand(sql, connection);
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Varchar, DefaultRowId);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return new RuntimeServerSettingsRecord(
                PublicCatalogEnabled: reader.GetBoolean(0),
                DefaultMaxRecordCount: reader.GetInt32(1),
                DefaultBasemapUrl: reader.IsDBNull(2) ? null : reader.GetString(2),
                MapboxToken: reader.IsDBNull(3) ? null : reader.GetString(3),
                UpdatedAt: reader.GetFieldValue<DateTimeOffset>(4),
                UpdatedBy: reader.IsDBNull(5) ? null : reader.GetString(5));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return null;
        }
    }

    public async Task<RuntimeServerSettingsRecord> SaveAsync(
        bool publicCatalogEnabled,
        int defaultMaxRecordCount,
        string? defaultBasemapUrl,
        string? mapboxToken,
        string? updatedBy,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await EnsureTableAsync(connection, cancellationToken).ConfigureAwait(false);

        var sql = $"""
            INSERT INTO {_table} (id, public_catalog_enabled, default_max_record_count, default_basemap_url, mapbox_token, updated_at, updated_by)
            VALUES (@id, @public_catalog_enabled, @default_max_record_count, @default_basemap_url, @mapbox_token, @updated_at, @updated_by)
            ON CONFLICT (id) DO UPDATE SET
                public_catalog_enabled = EXCLUDED.public_catalog_enabled,
                default_max_record_count = EXCLUDED.default_max_record_count,
                default_basemap_url = EXCLUDED.default_basemap_url,
                mapbox_token = EXCLUDED.mapbox_token,
                updated_at = EXCLUDED.updated_at,
                updated_by = EXCLUDED.updated_by
            """;

        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Varchar, DefaultRowId);
        cmd.Parameters.AddWithValue("public_catalog_enabled", NpgsqlDbType.Boolean, publicCatalogEnabled);
        cmd.Parameters.AddWithValue("default_max_record_count", NpgsqlDbType.Integer, defaultMaxRecordCount);
        cmd.Parameters.AddWithValue("default_basemap_url", NpgsqlDbType.Text, (object?)defaultBasemapUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("mapbox_token", NpgsqlDbType.Text, (object?)mapboxToken ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, now);
        cmd.Parameters.AddWithValue("updated_by", NpgsqlDbType.Varchar, (object?)updatedBy ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return new RuntimeServerSettingsRecord(
            publicCatalogEnabled,
            defaultMaxRecordCount,
            defaultBasemapUrl,
            mapboxToken,
            now,
            updatedBy);
    }

    private async Task EnsureTableAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (_tableEnsured)
        {
            return;
        }

        var sql = $"""
            CREATE TABLE IF NOT EXISTS {_table} (
                id                       VARCHAR(64)  PRIMARY KEY,
                public_catalog_enabled   BOOLEAN      NOT NULL DEFAULT TRUE,
                default_max_record_count INTEGER      NOT NULL DEFAULT 2000,
                default_basemap_url      TEXT,
                mapbox_token             TEXT,
                updated_at               TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
                updated_by               VARCHAR(256)
            )
            """;
        await using var cmd = new NpgsqlCommand(sql, connection);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _tableEnsured = true;
    }
}

internal sealed class PostgresDatabaseDiscoveryService : IPostgresDatabaseDiscoveryService
{
    public async Task<IReadOnlyList<string>> ListDatabasesAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = string.IsNullOrWhiteSpace(new NpgsqlConnectionStringBuilder(connectionString).Database)
                ? "postgres"
                : new NpgsqlConnectionStringBuilder(connectionString).Database,
            Timeout = 10,
            CommandTimeout = 10,
            Pooling = false
        };

        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = """
            SELECT datname
            FROM pg_database
            WHERE datistemplate = false
              AND datallowconn = true
            ORDER BY datname;
            """;

        var databases = new List<string>();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            databases.Add(reader.GetString(0));
        }

        return databases;
    }
}

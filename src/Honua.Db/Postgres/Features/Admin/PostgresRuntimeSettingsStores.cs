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

    public RuntimeCorsSettingsRecord? GetCached() => _cache?.Value;

    public async Task<RuntimeCorsSettingsRecord?> GetAsync(CancellationToken cancellationToken = default)
    {
        var existing = _cache;
        if (existing is not null && DateTimeOffset.UtcNow - existing.LoadedAt <= CacheTtl)
        {
            return existing.Value;
        }

        try
        {
            var record = await QueryCurrentAsync(cancellationToken).ConfigureAwait(false);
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
        RuntimeCorsSettingsUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var record = new RuntimeCorsSettingsRecord
        {
            AllowedOrigins = update.AllowedOrigins.ToArray(),
            AllowCredentials = update.AllowCredentials,
            PreflightMaxAgeMinutes = update.PreflightMaxAgeMinutes,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = update.UpdatedBy,
        };

        await UpsertRecordAsync(record, cancellationToken).ConfigureAwait(false);
        _cache = new CacheEntry(record, record.UpdatedAt!.Value);
        return record;
    }

    private async Task<RuntimeCorsSettingsRecord?> QueryCurrentAsync(CancellationToken cancellationToken)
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
            return null;
        }

        return new RuntimeCorsSettingsRecord
        {
            AllowedOrigins = reader.IsDBNull(0) ? [] : reader.GetFieldValue<string[]>(0),
            AllowCredentials = reader.GetBoolean(1),
            PreflightMaxAgeMinutes = reader.GetInt32(2),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(3),
            UpdatedBy = reader.IsDBNull(4) ? null : reader.GetString(4),
        };
    }

    private async Task UpsertRecordAsync(RuntimeCorsSettingsRecord record, CancellationToken cancellationToken)
    {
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
        cmd.Parameters.AddWithValue("allowed_origins", NpgsqlDbType.Array | NpgsqlDbType.Text, record.AllowedOrigins.ToArray());
        cmd.Parameters.AddWithValue("allow_credentials", NpgsqlDbType.Boolean, record.AllowCredentials);
        cmd.Parameters.AddWithValue("preflight_max_age_minutes", NpgsqlDbType.Integer, record.PreflightMaxAgeMinutes);
        cmd.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, record.UpdatedAt!.Value);
        cmd.Parameters.AddWithValue("updated_by", NpgsqlDbType.Varchar, (object?)record.UpdatedBy ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureTableAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (_tableEnsured)
        {
            return;
        }

        var ddl = $"""
            CREATE TABLE IF NOT EXISTS {_table} (
                id VARCHAR(64) PRIMARY KEY,
                allowed_origins TEXT[] NOT NULL DEFAULT '{{}}',
                allow_credentials BOOLEAN NOT NULL DEFAULT FALSE,
                preflight_max_age_minutes INTEGER NOT NULL DEFAULT 10,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                updated_by VARCHAR(255)
            )
            """;
        await using var cmd = new NpgsqlCommand(ddl, connection);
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
            return await QueryCurrentAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return null;
        }
    }

    public async Task<RuntimeServerSettingsRecord> SaveAsync(
        RuntimeServerSettingsUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var record = new RuntimeServerSettingsRecord
        {
            PublicCatalogEnabled = update.PublicCatalogEnabled,
            DefaultMaxRecordCount = update.DefaultMaxRecordCount,
            DefaultBasemapUrl = update.DefaultBasemapUrl,
            MapboxToken = update.MapboxToken,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = update.UpdatedBy,
        };

        await UpsertRecordAsync(record, cancellationToken).ConfigureAwait(false);
        return record;
    }

    private async Task<RuntimeServerSettingsRecord?> QueryCurrentAsync(CancellationToken cancellationToken)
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

        return new RuntimeServerSettingsRecord
        {
            PublicCatalogEnabled = reader.GetBoolean(0),
            DefaultMaxRecordCount = reader.GetInt32(1),
            DefaultBasemapUrl = reader.IsDBNull(2) ? null : reader.GetString(2),
            MapboxToken = reader.IsDBNull(3) ? null : reader.GetString(3),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(4),
            UpdatedBy = reader.IsDBNull(5) ? null : reader.GetString(5),
        };
    }

    private async Task UpsertRecordAsync(RuntimeServerSettingsRecord record, CancellationToken cancellationToken)
    {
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
        cmd.Parameters.AddWithValue("public_catalog_enabled", NpgsqlDbType.Boolean, record.PublicCatalogEnabled);
        cmd.Parameters.AddWithValue("default_max_record_count", NpgsqlDbType.Integer, record.DefaultMaxRecordCount);
        cmd.Parameters.AddWithValue("default_basemap_url", NpgsqlDbType.Text, (object?)record.DefaultBasemapUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("mapbox_token", NpgsqlDbType.Text, (object?)record.MapboxToken ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, record.UpdatedAt!.Value);
        cmd.Parameters.AddWithValue("updated_by", NpgsqlDbType.Varchar, (object?)record.UpdatedBy ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureTableAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (_tableEnsured)
        {
            return;
        }

        var ddl = $"""
            CREATE TABLE IF NOT EXISTS {_table} (
                id VARCHAR(64) PRIMARY KEY,
                public_catalog_enabled BOOLEAN NOT NULL DEFAULT TRUE,
                default_max_record_count INTEGER NOT NULL DEFAULT 10000,
                default_basemap_url TEXT,
                mapbox_token TEXT,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                updated_by VARCHAR(255)
            )
            """;
        await using var cmd = new NpgsqlCommand(ddl, connection);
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

        var csb = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            Timeout = 10,
            CommandTimeout = 10
        };
        if (string.IsNullOrWhiteSpace(csb.Database))
        {
            csb.Database = "postgres";
        }

        await using var connection = new NpgsqlConnection(csb.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = """
            SELECT datname
            FROM pg_database
            WHERE datistemplate = FALSE
              AND datallowconn = TRUE
            ORDER BY datname
            """;
        await using var cmd = new NpgsqlCommand(sql, connection);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var results = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }
}

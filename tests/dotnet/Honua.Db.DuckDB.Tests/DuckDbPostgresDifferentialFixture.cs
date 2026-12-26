// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using DuckDB.NET.Data;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.FeatureStore;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Honua.Db.DuckDB.Tests;

public sealed class DuckDbPostgresDifferentialFixture : IAsyncLifetime
{
    public const string EnvVar = "HONUA_TEST_POSTGRES";
    public const int LayerId = 0;

    internal static readonly SeedRow[] SeedRows =
    [
        new(5, -122.05, 37.05, "Parcel 5", "residential", 123.45m, null),
        new(1, -122.01, 37.01, "Parcel 1", "commercial", 0.01m, 10),
        new(8, null, null, "Parcel 8", "industrial", 99999.99m, 0),
        new(2, -122.02, 37.02, "Parcel 2", "residential", 500.00m, -5),
        new(7, -122.07, 37.07, "Parcel 7", null, null, 25),
        new(3, -122.03, 37.03, "Parcel 3", "commercial", 250.50m, 10),
        new(6, -122.06, 37.06, null, "residential", 0.00m, 40),
        new(4, -122.04, 37.04, "O'Connor", "industrial", 75.25m, 15)
    ];

    private PostgreSqlContainer? _postgres;
    private DuckDBSpatialBootstrap? _spatialBootstrap;
    private string? _dbPath;

    public bool IsEnabled => string.Equals(Environment.GetEnvironmentVariable(EnvVar), "1", StringComparison.Ordinal);

    internal DuckDBFeatureStore Store { get; private set; } = null!;

    internal string PostgresConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        if (!IsEnabled)
        {
            return;
        }

        await StartPostgresAsync();
        await SeedDuckDbAsync();
    }

    public async Task DisposeAsync()
    {
        _spatialBootstrap?.Dispose();

        if (_dbPath is not null)
        {
            try
            {
                File.Delete(_dbPath);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp DuckDB file.
            }
        }

        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }
    }

    private async Task StartPostgresAsync()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage(PostgresDefaultImage.Value)
            .Build();
        await _postgres.StartAsync();
        PostgresConnectionString = _postgres.GetConnectionString();

        await using var conn = new NpgsqlConnection(PostgresConnectionString);
        await conn.OpenAsync();
        await ExecutePostgresAsync(conn, "CREATE EXTENSION IF NOT EXISTS postgis");
        await ExecutePostgresAsync(conn, """
            CREATE TABLE public.parcels (
                id BIGINT PRIMARY KEY,
                geom geometry(Point, 4326),
                name TEXT,
                category TEXT,
                price NUMERIC(12, 2),
                score INTEGER
            )
            """);

        foreach (var row in SeedRows)
        {
            await InsertPostgresRowAsync(conn, row);
        }
    }

    private async Task SeedDuckDbAsync()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"honua_diff_{Guid.NewGuid():N}.duckdb");
        var connectionString = $"Data Source={_dbPath}";

        await using var conn = new DuckDBConnection(connectionString);
        await conn.OpenAsync();
        _spatialBootstrap = new DuckDBSpatialBootstrap(extensionPath: null, NullLogger<DuckDBSpatialBootstrap>.Instance);
        await _spatialBootstrap.EnsureSpatialExtensionAsync(conn, CancellationToken.None);

        await ExecuteDuckDbAsync(conn, """
            CREATE TABLE parcels (
                id BIGINT PRIMARY KEY,
                geom GEOMETRY,
                name VARCHAR,
                category VARCHAR,
                price DECIMAL(12, 2),
                score INTEGER
            )
            """);

        foreach (var row in SeedRows)
        {
            await ExecuteDuckDbAsync(conn, BuildDuckDbInsertSql(row));
        }

        var mapping = new DuckDBLayerMapping
        {
            LayerId = LayerId,
            TableName = "parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name", "category", "price", "score"]
        };

        var registry = new DuckDBLayerRegistry([mapping]);
        var provider = new DiffFileConnectionProvider(connectionString, _spatialBootstrap);
        var queryBuilder = new DuckDBFeatureQueryBuilder(registry);
        var dataAccess = new DuckDBFeatureDataAccess(provider, registry, null, NullLogger<DuckDBFeatureDataAccess>.Instance);
        var cacheManager = new DuckDBFeatureCacheManager(registry);
        Store = new DuckDBFeatureStore(queryBuilder, dataAccess, cacheManager, readSecurity: new LayerReadSecurityResolver(null, null, null, null));
    }

    private static async Task InsertPostgresRowAsync(NpgsqlConnection conn, SeedRow row)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO public.parcels (id, geom, name, category, price, score)
            VALUES (
                @id,
                CASE WHEN @lon::double precision IS NULL THEN NULL ELSE ST_SetSRID(ST_MakePoint(@lon::double precision, @lat::double precision), 4326) END,
                @name,
                @category,
                @price,
                @score)
            """;
        cmd.Parameters.AddWithValue("id", row.Id);
        cmd.Parameters.AddWithValue("lon", row.Lon is { } lon ? lon : DBNull.Value);
        cmd.Parameters.AddWithValue("lat", row.Lat is { } lat ? lat : DBNull.Value);
        cmd.Parameters.AddWithValue("name", (object?)row.Name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("category", (object?)row.Category ?? DBNull.Value);
        cmd.Parameters.AddWithValue("price", row.Price is { } price ? price : DBNull.Value);
        cmd.Parameters.AddWithValue("score", row.Score is { } score ? score : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string BuildDuckDbInsertSql(SeedRow row)
    {
        var geom = row.Lon.HasValue && row.Lat.HasValue
            ? FormattableString.Invariant($"ST_Point({row.Lon.Value}, {row.Lat.Value})")
            : "NULL";
        var name = SqlLiteral(row.Name);
        var category = SqlLiteral(row.Category);
        var price = row.Price.HasValue ? row.Price.Value.ToString("F2", CultureInfo.InvariantCulture) : "NULL";
        var score = row.Score.HasValue ? row.Score.Value.ToString(CultureInfo.InvariantCulture) : "NULL";
        return FormattableString.Invariant($"INSERT INTO parcels VALUES ({row.Id}, {geom}, {name}, {category}, {price}, {score})");
    }

    private static string SqlLiteral(string? value)
        => value is null ? "NULL" : "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static async Task ExecutePostgresAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteDuckDbAsync(DuckDBConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    internal sealed record SeedRow(
        long Id,
        double? Lon,
        double? Lat,
        string? Name,
        string? Category,
        decimal? Price,
        int? Score);

    private sealed class DiffFileConnectionProvider(string connectionString, DuckDBSpatialBootstrap bootstrap)
        : Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => connectionString;

        public async Task<System.Data.Common.DbConnection> OpenConnectionAsync(CancellationToken ct = default)
        {
            var connection = new DuckDBConnection(connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await bootstrap.EnsureSpatialExtensionAsync(connection, ct).ConfigureAwait(false);
            return connection;
        }

        public Task<(System.Data.Common.DbConnection, System.Data.Common.DbTransaction)> OpenTransactionAsync(
            System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.RepeatableRead,
            CancellationToken ct = default)
            => throw new NotSupportedException("Transactions not supported in differential test provider.");

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken ct = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken ct = default)
            => operation();
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;
using Npgsql;

namespace Honua.Server.Tests.Infrastructure;

public class DatabaseFixtureAdapter : IDatabaseFixture
{
    private readonly PostgresFixture _postgresFixture;

    public DatabaseFixtureAdapter()
    {
        _postgresFixture = new PostgresFixture();
    }

    public PostgresFixture Postgres => _postgresFixture;

    public NpgsqlDataSource DataSource => _postgresFixture.DataSource;

    public string ConnectionString => _postgresFixture.ConnectionString;

    public Task InitializeAsync() => InitializeAsync(_postgresFixture);

    protected virtual Task InitializeAsync(PostgresFixture postgres) => postgres.InitializeAsync();

    public async Task DisposeAsync()
    {
        await _postgresFixture.DisposeAsync();
    }

    public async Task<string> CreateIsolatedSchemaAsync(string testClassName)
    {
        return await _postgresFixture.CreateIsolatedSchemaAsync(testClassName);
    }

    public async Task DropSchemaAsync(string schemaName)
    {
        await _postgresFixture.DropSchemaAsync(schemaName);
    }

    public async Task ExecuteAsync(string sql, string? schemaName = null)
    {
        await _postgresFixture.ExecuteAsync(sql, schemaName);
    }

    public async Task CreateSchemaUnderLockAsync(string schemaName)
    {
        await _postgresFixture.CreateSchemaUnderLockAsync(schemaName);
    }

    public async Task ExecuteDdlUnderLockAsync(string sql, string? schemaName = null)
    {
        await _postgresFixture.ExecuteDdlUnderLockAsync(sql, schemaName);
    }

    public async Task ApplyGlobalSeedSqlAsync(string sql, string? schemaName = null)
    {
        await _postgresFixture.ApplyGlobalSeedSqlAsync(sql, schemaName);
    }

    public Task<DbUp.Engine.DatabaseUpgradeResult> RunEmbeddedMigrationsUnderLockAsync(
        string schemaName,
        System.Reflection.Assembly migrationsAssembly)
    {
        return _postgresFixture.RunEmbeddedMigrationsUnderLockAsync(
            schemaName,
            ConnectionString,
            migrationsAssembly);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Server.Startup;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Honua.Server.Tests.Features.Admin;

// A database migrated exactly as a default install (Database:Schema unset), reached through the
// data source the server itself builds for that configuration.
internal sealed class DefaultInstallDatabase : IAsyncDisposable
{
    private readonly PostgresFixture _postgres = new();
    private string _databaseName = null!;

    public IConfiguration Configuration { get; } =
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

    public string ConnectionString { get; private set; } = null!;

    public NpgsqlDataSource ServerDataSource { get; private set; } = null!;

    public TestDatabaseConnectionProvider ServerConnections => new(ServerDataSource);

    public PostgresSchemaConfiguration SchemaConfiguration => PostgresSchemaConfiguration.FromConfiguration(Configuration);

    public static async Task<DefaultInstallDatabase> CreateAsync(
        string testClassName,
        Func<string, Task>? beforeMigrate = null)
    {
        var database = new DefaultInstallDatabase();
        await database._postgres.InitializeAsync();
        database.ConnectionString = await database._postgres.CreateIsolatedDatabaseAsync(testClassName);
        database._databaseName = new NpgsqlConnectionStringBuilder(database.ConnectionString).Database!;
        if (beforeMigrate is not null)
        {
            await beforeMigrate(database.ConnectionString);
        }
        await database.MigrateAsync();
        database.ServerDataSource = PostgresDataSourceFactory.Create(
            database.ConnectionString,
            schemaHeadersEnabled: false,
            PostgresDataSourceFactory.ResolveConnectionLimits(database.Configuration),
            defaultSchema: database.Configuration["Database:Schema"],
            DatabaseSessionSettingsOptions.ResolveMode(database.Configuration));
        return database;
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = await ServerDataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<long> CountAsync(string relation)
    {
        await using var connection = await ServerDataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {relation}", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        if (ServerDataSource is not null)
        {
            await ServerDataSource.DisposeAsync();
        }

        NpgsqlConnection.ClearAllPools();
        await _postgres.DropDatabaseAsync(_databaseName);
        await _postgres.DisposeAsync();
    }

    private async Task MigrateAsync()
    {
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, Configuration),
            ServerCoreSchemaMigrations.Manifest,
            configuration: Configuration);
        var result = await runner.RunMigrationsAsync(ConnectionString, typeof(Program).Assembly);
        if (!result.Successful)
        {
            throw new InvalidOperationException("Default-install migrations failed: " + result.ErrorMessage);
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Npgsql;

namespace Honua.TestKit;

// One database per migration set, built by the production migration runner. Test databases are
// clones of it, so every test reads the schema, defaults and journal an installed server has.
internal static class PostgresTemplateDatabase
{
    internal const string ProvisionedExtensionsSql =
        "CREATE EXTENSION IF NOT EXISTS postgis; CREATE EXTENSION IF NOT EXISTS postgis_raster; " +
        "CREATE EXTENSION IF NOT EXISTS unaccent; CREATE EXTENSION IF NOT EXISTS pgcrypto; " +
        "CREATE EXTENSION IF NOT EXISTS pg_trgm;";

    private const string TemplatePrefix = "honua_template_";
    private const string RunDatabasePrefix = "honua_run_";
    private const long TemplateBuildLockKey = 6_302_118_457_220_913_773;
    private static readonly TimeSpan AbandonedRunDatabaseAge = TimeSpan.FromHours(12);
    private static readonly Lazy<string> _templateName = new(ComputeTemplateName);

    internal static string TemplateName => _templateName.Value;

    internal static async Task EnsureBuiltAsync(NpgsqlDataSource server, CancellationToken cancellationToken = default)
    {
        await using var connection = await server.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, $"SELECT pg_advisory_lock({TemplateBuildLockKey});", cancellationToken).ConfigureAwait(false);
        try
        {
            if (await DatabaseExistsAsync(connection, TemplateName, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var buildName = TemplateName + "_build";
            await ExecuteAsync(connection, $"DROP DATABASE IF EXISTS \"{buildName}\" WITH (FORCE);", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, $"CREATE DATABASE \"{buildName}\";", cancellationToken).ConfigureAwait(false);
            try
            {
                await MigrateAsync(ConnectionStringFor(server, buildName), cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, $"ALTER DATABASE \"{buildName}\" RENAME TO \"{TemplateName}\";", cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await ExecuteAsync(connection, $"DROP DATABASE IF EXISTS \"{buildName}\" WITH (FORCE);", CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            await DropSupersededDatabasesAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ExecuteAsync(connection, $"SELECT pg_advisory_unlock({TemplateBuildLockKey});", CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static async Task CloneAsync(NpgsqlDataSource server, string databaseName, CancellationToken cancellationToken = default)
    {
        try
        {
            await CreateFromTemplateAsync(server, databaseName, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // A checkout on another migration set sharing this server replaced the template.
            await EnsureBuiltAsync(server, cancellationToken).ConfigureAwait(false);
            await CreateFromTemplateAsync(server, databaseName, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task CreateFromTemplateAsync(NpgsqlDataSource server, string databaseName, CancellationToken cancellationToken)
    {
        await using var connection = await server.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, $"CREATE DATABASE \"{databaseName}\" TEMPLATE \"{TemplateName}\";", cancellationToken).ConfigureAwait(false);
    }

    internal static string CreateRunDatabaseName()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{RunDatabasePrefix}{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{Guid.NewGuid():N}");

    // The server data source keeps its password so clones can be addressed; the strings handed to test
    // hosts carry no Persist Security Info keyword, which secure-connection validation refuses.
    internal static NpgsqlDataSource OpenServer(string serverConnectionString)
        => new NpgsqlDataSourceBuilder(serverConnectionString)
        {
            ConnectionStringBuilder = { PersistSecurityInfo = true, MinPoolSize = 0, ConnectionIdleLifetime = 15, ConnectionPruningInterval = 5 },
        }.Build();

    internal static string ConnectionStringFor(NpgsqlDataSource server, string databaseName)
    {
        var builder = new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = databaseName };
        builder.Remove("Persist Security Info");
        return builder.ToString();
    }

    internal static async Task MigrateAsync(string connectionString, CancellationToken cancellationToken)
    {
        var unpooledConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
        }.ConnectionString;
        await using (var connection = new NpgsqlConnection(unpooledConnectionString))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, ProvisionedExtensionsSql, cancellationToken).ConfigureAwait(false);
        }

        var manifest = TemplateMigrationManifest.Manifest;
        var runner = new PostgresDatabaseMigrationRunner(new PostgresCoreSchemaGuard(manifest), manifest);
        var result = await runner.RunMigrationsAsync(connectionString, typeof(TemplateMigrationManifest).Assembly, cancellationToken).ConfigureAwait(false);
        if (!result.Successful)
        {
            throw new InvalidOperationException(
                $"The production migration runner could not build the test template database: {result.Error?.Message ?? result.ErrorMessage}",
                result.Error);
        }
    }

    // Templates of other migration sets and run databases a killed test process left behind.
    private static async Task DropSupersededDatabasesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var abandonedBefore = DateTimeOffset.UtcNow.Subtract(AbandonedRunDatabaseAge).ToUnixTimeSeconds();
        var superseded = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT datname FROM pg_database WHERE datname LIKE 'honua\\_template\\_%' OR datname LIKE 'honua\\_run\\_%';";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var name = reader.GetString(0);
                if (IsSupersededTemplate(name) || IsAbandonedRunDatabase(name, abandonedBefore))
                {
                    superseded.Add(name);
                }
            }
        }

        foreach (var name in superseded)
        {
            try
            {
                await ExecuteAsync(connection, $"DROP DATABASE IF EXISTS \"{name}\";", cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ObjectInUse)
            {
                // Another test process on an older migration set is cloning or using it.
            }
        }
    }

    private static bool IsSupersededTemplate(string name)
        => name.StartsWith(TemplatePrefix, StringComparison.Ordinal)
           && !name.StartsWith(TemplateName, StringComparison.Ordinal);

    private static bool IsAbandonedRunDatabase(string name, long abandonedBefore)
    {
        if (!name.StartsWith(RunDatabasePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var createdAt = name.AsSpan(RunDatabasePrefix.Length);
        var separator = createdAt.IndexOf('_');
        return separator > 0
               && long.TryParse(createdAt[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
               && seconds < abandonedBefore;
    }

    private static async Task<bool> DatabaseExistsAsync(NpgsqlConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name);";
        _ = command.Parameters.AddWithValue("name", name);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Keyed by every script the runner can apply, so a changed or added migration builds a new template.
    private static string ComputeTemplateName()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(ProvisionedExtensionsSql));
        foreach (var assembly in new[] { typeof(PostgresTemplateDatabase).Assembly, typeof(PostgresDatabaseMigrationRunner).Assembly })
        {
            foreach (var resource in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
            {
                if (!resource.EndsWith(".sql", StringComparison.Ordinal) && !resource.EndsWith(".sql.template", StringComparison.Ordinal))
                {
                    continue;
                }

                hash.AppendData(Encoding.UTF8.GetBytes(resource));
                using var stream = assembly.GetManifestResourceStream(resource)!;
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                hash.AppendData(memory.ToArray());
            }
        }

        return TemplatePrefix + Convert.ToHexStringLower(hash.GetHashAndReset())[..24];
    }
}

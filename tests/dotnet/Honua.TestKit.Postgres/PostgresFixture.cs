// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using System.Security.Cryptography;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Seeding;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Honua.TestKit;

public sealed partial class PostgresFixture : IAsyncLifetime, IIsolatedSchemaFixture
{
    // Fixtures share process-wide state by default; _sharedLock serializes lifecycle mutations.
    // The process-wide state outlives its last reference for IdleReleaseDelay so sequential
    // isolated WebAppFixture tests do not re-create the pool and re-run embedded migrations on
    // every case; per-test state keeps isolation via per-fixture schemas.
    private static readonly SemaphoreSlim _sharedLock = new(1, 1);
    private static readonly TimeSpan ProcessExitDisposalLimit = TimeSpan.FromSeconds(10);
    private static readonly PostgresSharedState GlobalSharedState = new()
    {
        IdleReleaseDelay = TimeSpan.FromSeconds(30),
    };
    private static int _processExitHooked;
    private readonly PostgresSharedState SharedState;

    internal sealed class PostgresSharedState
    {
        public IAsyncDisposable? SharedContainer { get; set; }
        public NpgsqlDataSource? SharedDataSource { get; set; }
        public NpgsqlDataSource? ServerDataSource { get; set; }
        public string? SharedConnectionString { get; set; }
        public int SharedRefCount { get; set; }
        public bool SharedInitialized { get; set; }
        public bool BoundedResources { get; set; }
        public TimeSpan IdleReleaseDelay { get; set; }
        public SemaphoreSlim SchemaMutationGate { get; } = new(1, 1);
        internal CancellationTokenSource? PendingRelease { get; set; }

        private static async Task DropRunDatabaseAsync(NpgsqlDataSource server, string runDatabase)
        {
            NpgsqlConnection.ClearAllPools();
            await using var command = server.CreateCommand($"DROP DATABASE IF EXISTS \"{runDatabase}\" WITH (FORCE);");
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        internal void CancelPendingRelease()
        {
            var pending = PendingRelease;
            PendingRelease = null;
            if (pending is null)
            {
                return;
            }

            pending.Cancel();
            pending.Dispose();
        }

        internal async Task ResetAsync()
        {
            CancelPendingRelease();
            var dataSource = SharedDataSource;
            var server = ServerDataSource;
            var runDatabase = SharedConnectionString is { } shared ? new NpgsqlConnectionStringBuilder(shared).Database : null;
            var container = SharedContainer;
            SharedDataSource = null;
            ServerDataSource = null;
            SharedContainer = null;
            SharedConnectionString = null;
            SharedInitialized = false;
            BoundedResources = false;

            try
            {
                if (dataSource is not null)
                    await dataSource.DisposeAsync().ConfigureAwait(false);
                if (server is not null && container is null && runDatabase is not null)
                    await DropRunDatabaseAsync(server, runDatabase).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (server is not null)
                        await server.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (container is not null)
                        await container.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }
    private const string ExternalConnectionStringEnv = "HONUA_TEST_DB_URL";
    private const string SeedPathEnv = "HONUA_TEST_DB_SEED_PATH";
    private const string SeedProfileEnv = "HONUA_TEST_DB_SEED_PROFILE";
    private const int DropSchemaCommandTimeoutSeconds = 30;
    private const int DropSchemaMaxAttempts = 3;
    private const int InitializationMaxAttempts = 5;
    private string? _connectionString;
    private readonly bool _boundedResources;
    private bool _hasSharedReference;

    public PostgresFixture() : this(boundedResources: false)
    {
    }

    internal PostgresFixture(bool boundedResources, PostgresSharedState? sharedState = null)
    {
        _boundedResources = boundedResources;
        SharedState = sharedState ?? GlobalSharedState;
    }

    public string ConnectionString => _connectionString ?? throw new InvalidOperationException("Postgres fixture not initialized.");

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _sharedLock.WaitAsync();
        try
        {
            if (_hasSharedReference) return;
            SharedState.CancelPendingRelease();
            await EnsureBoundedContainerCompatibilityAsync().ConfigureAwait(false);
            if (!SharedState.SharedInitialized)
            {
                try
                {
                    var externalConnectionString = Environment.GetEnvironmentVariable(ExternalConnectionStringEnv);
                    if (ShouldStartContainer(externalConnectionString))
                    {
                        var containerBuilder = new PostgreSqlBuilder()
                            .WithImage("postgis/postgis:18-3.6")
                            .WithDatabase("honua_test")
                            .WithUsername("test")
                            .WithPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))
                            .WithEnvironment("POSTGIS_GDAL_ENABLED_DRIVERS", "ENABLE_ALL")
                            .WithCommand("-c", "max_connections=200");
                        if (_boundedResources)
                        {
                            containerBuilder = containerBuilder.WithCreateParameterModifier(parameters =>
                            {
                                parameters.HostConfig.Memory = 2L * 1024 * 1024 * 1024;
                                parameters.HostConfig.MemorySwap = parameters.HostConfig.Memory;
                                parameters.HostConfig.NanoCPUs = 2_000_000_000;
                                parameters.HostConfig.PidsLimit = 256;
                            });
                        }
                        var container = containerBuilder.Build();
                        SharedState.SharedContainer = container;
                        SharedState.BoundedResources = _boundedResources;
                        await container.StartAsync();
                        var publishedConnectionString = container.GetConnectionString();
                        SharedState.SharedConnectionString = publishedConnectionString;
                        await PostgresEndpointProbe.WaitUntilAcceptingAsync(publishedConnectionString).ConfigureAwait(false);
                    }
                    else
                    {
                        SharedState.SharedConnectionString = externalConnectionString;
                    }

                    var serverConnectionString = SharedState.SharedConnectionString
                        ?? throw new InvalidOperationException("Postgres fixture has no connection string.");
                    SharedState.SharedConnectionString = null;
                    var server = PostgresTemplateDatabase.OpenServer(serverConnectionString);
                    SharedState.ServerDataSource = server;

                    // Every test process works in its own clone of the migrated template, so the honua
                    // schema starts as an installed server's and no earlier run's rows leak in.
                    var runDatabase = PostgresTemplateDatabase.CreateRunDatabaseName();
                    await ExecuteWithInitializationRetryAsync(async () =>
                    {
                        await PostgresTemplateDatabase.EnsureBuiltAsync(server).ConfigureAwait(false);
                        await PostgresTemplateDatabase.CloneAsync(server, runDatabase).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    var connectionString = PostgresTemplateDatabase.ConnectionStringFor(server, runDatabase);
                    SharedState.SharedConnectionString = connectionString;
                    SharedState.SharedDataSource = BuildPooledDataSource(connectionString);

                    SharedState.SharedInitialized = true;
                    if (ReferenceEquals(SharedState, GlobalSharedState))
                    {
                        HookProcessExit();
                    }
                }
                catch
                {
                    await ResetSharedStateAsync().ConfigureAwait(false);
                    throw;
                }
            }

            SharedState.SharedRefCount++;
            _hasSharedReference = true;
            _connectionString = SharedState.SharedConnectionString;
            DataSource = SharedState.SharedDataSource ?? throw new InvalidOperationException("Shared data source not initialized.");
        }
        finally
        {
            _sharedLock.Release();
        }
    }

    private async Task EnsureBoundedContainerCompatibilityAsync()
    {
        if (!_boundedResources || SharedState.SharedContainer is null || SharedState.BoundedResources)
        {
            return;
        }

        if (SharedState.SharedRefCount > 0)
        {
            throw new InvalidOperationException("A bounded fixture cannot reuse an unbounded Postgres container.");
        }

        await ResetSharedStateAsync().ConfigureAwait(false);
    }

    private static NpgsqlDataSource BuildPooledDataSource(string connectionString)
    {
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        dataSourceBuilder.ConnectionStringBuilder.MinPoolSize = 0;
        dataSourceBuilder.ConnectionStringBuilder.ConnectionIdleLifetime = 15;
        dataSourceBuilder.ConnectionStringBuilder.ConnectionPruningInterval = 5;
        return dataSourceBuilder.Build();
    }

    public async Task DisposeAsync()
    {
        await ReleasePrivateDatabaseAsync().ConfigureAwait(false);
        await _sharedLock.WaitAsync();
        try
        {
            if (!_hasSharedReference) return;
            _hasSharedReference = false;
            SharedState.SharedRefCount--;

            if (SharedState.SharedRefCount == 0 && SharedState.SharedInitialized)
            {
                if (SharedState.IdleReleaseDelay <= TimeSpan.Zero)
                {
                    await ResetSharedStateAsync().ConfigureAwait(false);
                }
                else
                {
                    SharedState.CancelPendingRelease();
                    var pending = new CancellationTokenSource();
                    SharedState.PendingRelease = pending;
                    _ = ReleaseWhenIdleAsync(SharedState, pending);
                }
            }
        }
        finally
        {
            _sharedLock.Release();
        }
    }

    internal static Task ReleaseIdleNowAsync() => ReleaseIdleNowAsync(GlobalSharedState);

    internal static async Task ReleaseIdleNowAsync(PostgresSharedState state)
    {
        await _sharedLock.WaitAsync().ConfigureAwait(false);
        try
        {
            state.CancelPendingRelease();
            if (state.SharedRefCount == 0 && state.SharedInitialized)
            {
                await state.ResetAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _sharedLock.Release();
        }
    }

    private static async Task ReleaseWhenIdleAsync(PostgresSharedState state, CancellationTokenSource pending)
    {
        try
        {
            await Task.Delay(state.IdleReleaseDelay, pending.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await _sharedLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(state.PendingRelease, pending))
            {
                state.CancelPendingRelease();
                if (state.SharedRefCount == 0 && state.SharedInitialized)
                {
                    await state.ResetAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception)
        {
            // No test awaits this release; report a disposal failure instead of dropping it.
            await Console.Error.WriteLineAsync($"Shared Postgres fixture idle release failed: {exception}");
        }
        finally
        {
            _sharedLock.Release();
        }
    }

    private static void HookProcessExit()
    {
        if (Interlocked.Exchange(ref _processExitHooked, 1) == 0)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                ReleaseIdleNowAsync().Wait(ProcessExitDisposalLimit);
        }
    }

    public async Task<string> CreateIsolatedSchemaAsync(string testClassName)
    {
        return await CreateIsolatedSchemaInternalAsync(testClassName, applySeed: true).ConfigureAwait(false);
    }

    internal async Task<string> CreateIsolatedSchemaInternalAsync(string testClassName, bool applySeed)
    {
        var schemaName = CreateIsolatedIdentifier(testClassName);

        // CREATE SCHEMA writes pg_namespace and churns the shared pg_catalog
        // (pg_class/pg_depend) exactly like the already-serialized DROP SCHEMA ... CASCADE
        // teardown. Without the advisory lock that schema drop and the post-create
        // migration/seed take, a per-test CREATE SCHEMA in one collection would race a locked
        // DROP SCHEMA CASCADE in another and the two would acquire catalog locks in interleaved
        // order — a 40P01 deadlock. Serialize creation on the same lock so all schema-namespace
        // DDL orders behind in-flight schema mutation instead of deadlocking it.
        await CreateSchemaUnderLockAsync(schemaName).ConfigureAwait(false);

        var seedPath = applySeed ? Environment.GetEnvironmentVariable(SeedPathEnv) : null;
        if (!string.IsNullOrWhiteSpace(seedPath))
        {
            var profile = Environment.GetEnvironmentVariable(SeedProfileEnv);
            await SeedRunner.ApplyAsync(DataSource, seedPath, schemaName, profile);
        }

        return schemaName;
    }

    // A database the production migration runner built: cloned from the run's template, so it costs a
    // file copy rather than a migration run.
    public async Task<string> CreateMigratedDatabaseAsync(string testClassName)
    {
        var server = SharedState.ServerDataSource ?? throw new InvalidOperationException("Postgres fixture not initialized.");
        var databaseName = CreateIsolatedIdentifier(testClassName);
        await ExecuteWithInitializationRetryAsync(() => PostgresTemplateDatabase.CloneAsync(server, databaseName)).ConfigureAwait(false);
        return PostgresTemplateDatabase.ConnectionStringFor(server, databaseName);
    }

    public async Task<MigratedDatabase> LeaseMigratedDatabaseAsync(string testClassName)
    {
        var connectionString = await CreateMigratedDatabaseAsync(testClassName).ConfigureAwait(false);
        return new MigratedDatabase(this, connectionString);
    }

    public async Task<string> CreateIsolatedDatabaseAsync(string testClassName)
    {
        var databaseName = CreateIsolatedIdentifier(testClassName);

        // CREATE DATABASE cannot run inside a transaction/pooled session that holds other
        // state, so use a dedicated connection on the bootstrap data source.
        await using (var conn = await DataSource.OpenConnectionAsync().ConfigureAwait(false))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{databaseName}\";";
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var databaseConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Database = databaseName,
        }.ToString();

        // Enable the same extensions the shared container provisions, so migrations that
        // depend on PostGIS/pgcrypto behave identically in the isolated database.
        try
        {
            await ExecuteWithInitializationRetryAsync(async () =>
            {
                await using var conn = new NpgsqlConnection(databaseConnectionString);
                await conn.OpenAsync().ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = PostgresTemplateDatabase.ProvisionedExtensionsSql;
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception initializationError)
        {
            try
            {
                await DropDatabaseAsync(databaseName).ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Isolated database initialization and cleanup failed.", initializationError, cleanupError);
            }
            throw;
        }

        return databaseConnectionString;
    }

    public async Task DropDatabaseAsync(string databaseName)
    {
        Exception? lastTransient = null;

        for (var attempt = 1; attempt <= DropSchemaMaxAttempts; attempt++)
        {
            try
            {
                // Flush any idle physical connections Npgsql still holds for the
                // target database in process-wide pools. The per-test NpgsqlDataSource
                // is disposed before this runs, but seed/migration paths that opened
                // connections from a bare connection string can leave pooled backends
                // that re-appear in pg_stat_activity between the terminate and the drop
                // (the classic "database is being accessed by other users" race).
                NpgsqlConnection.ClearAllPools();

                await using var conn = await DataSource.OpenConnectionAsync().ConfigureAwait(false);

                // Terminate any lingering backends so DROP DATABASE is not blocked by
                // connections still settling in the pool.
                await using (var terminateCmd = conn.CreateCommand())
                {
                    terminateCmd.CommandText = """
                        SELECT pg_terminate_backend(pid)
                        FROM pg_stat_activity
                        WHERE datname = @datname AND pid <> pg_backend_pid();
                        """;
                    _ = terminateCmd.Parameters.AddWithValue("datname", databaseName);
                    terminateCmd.CommandTimeout = DropSchemaCommandTimeoutSeconds;
                    await terminateCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                // DROP DATABASE ... WITH (FORCE) (PostgreSQL 13+) terminates any
                // backend that reconnects after the explicit terminate above, closing
                // the race window that the plain DROP leaves open.
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE);";
                cmd.CommandTimeout = DropSchemaCommandTimeoutSeconds;
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsTransientDropSchemaFailure(ex))
            {
                lastTransient = ex;
                if (attempt == DropSchemaMaxAttempts)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt)).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            $"Failed to drop database '{databaseName}' after {DropSchemaMaxAttempts} attempts.",
            lastTransient);
    }

    public async Task DropSchemaAsync(string schemaName)
    {
        Exception? lastTransient = null;

        for (var attempt = 1; attempt <= DropSchemaMaxAttempts; attempt++)
        {
            try
            {
                await RunUnderSchemaMutationLockAsync(async () =>
                {
                    await using var conn = await DataSource.OpenConnectionAsync().ConfigureAwait(false);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"DROP SCHEMA IF EXISTS {schemaName} CASCADE;";
                    cmd.CommandTimeout = DropSchemaCommandTimeoutSeconds;
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsTransientDropSchemaFailure(ex))
            {
                lastTransient = ex;
                if (attempt == DropSchemaMaxAttempts)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt)).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            $"Failed to drop schema '{schemaName}' after {DropSchemaMaxAttempts} attempts.",
            lastTransient);
    }

    public Task CreateSchemaUnderLockAsync(string schemaName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);

        return RunUnderSchemaMutationLockAsync(
            async () =>
            {
                await using var conn = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"CREATE SCHEMA {schemaName};";
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    Task IIsolatedSchemaFixture.ExecuteDdlUnderLockAsync(string sql, string? schemaName)
        => ExecuteDdlUnderLockAsync(sql, schemaName, CancellationToken.None);

    public Task ExecuteDdlUnderLockAsync(string sql, string? schemaName = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        return RunUnderSchemaMutationLockAsync(
            async () =>
            {
                await using var conn = await GetConnectionAsync(schemaName).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public async Task<NpgsqlConnection> GetConnectionAsync(string? schemaName = null)
    {
        var conn = await DataSource.OpenConnectionAsync();

        if (schemaName is not null)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET search_path TO {schemaName}, public;";
            await cmd.ExecuteNonQueryAsync();
        }

        return conn;
    }

    public async Task ExecuteAsync(string sql, string? schemaName = null)
    {
        await using var conn = await GetConnectionAsync(schemaName);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public Task InstallRasterBlocksAsync(string schemaName)
        => RunUnderSchemaMutationLockAsync(() => ExecuteAsync(RasterBlockStorage.Ddl(schemaName), schemaName));

    public async Task CreateRasterDataTableAsync(string schemaName)
    {
        await ExecuteAsync(RasterBlockStorage.RasterDataTableDdl, schemaName);
        await InstallRasterBlocksAsync(schemaName);
    }

    public async Task RunUnderSchemaMutationLockAsync(Func<Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using (await AcquireSchemaMutationLockAsync(cancellationToken).ConfigureAwait(false))
                {
                    await action().ConfigureAwait(false);
                    return;
                }
            }
            catch (PostgresException ex) when (attempt < maxAttempts && IsTransientLockFailure(ex))
            {
                // Deadlock / serialization victim: its transaction is fully rolled back, so retry
                // is safe. The lock lease is already disposed before backing off and retrying.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken).ConfigureAwait(false);
        }
    }

    // Takes the schema-mutation advisory lock shared with SeedRunner and holds it until the
    // returned handle is disposed. Use it when a test writes process-global rows (for example
    // honua.raster_data) and must also read them back before any parallel fixture seed runs;
    // RunUnderSchemaMutationLockAsync covers a single action instead.
    public async Task<IAsyncDisposable> AcquireSchemaMutationLockAsync(CancellationToken cancellationToken = default)
    {
        // Serialize in-process waiters before checking out a physical connection so parallel test
        // classes cannot exhaust SharedDataSource while queued behind pg_advisory_lock.
        await SharedState.SchemaMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        NpgsqlConnection? lockConnection = null;
        try
        {
            lockConnection = await GetConnectionAsync().ConfigureAwait(false);
            await ExecuteAdvisoryLockCommandAsync(lockConnection, "SELECT pg_advisory_lock(@key);", cancellationToken).ConfigureAwait(false);
            return new SchemaMutationLockLease(lockConnection, SharedState.SchemaMutationGate);
        }
        catch
        {
            if (lockConnection is not null)
            {
                await lockConnection.DisposeAsync().ConfigureAwait(false);
            }

            SharedState.SchemaMutationGate.Release();
            throw;
        }
    }

    private sealed class SchemaMutationLockLease(
        NpgsqlConnection lockConnection,
        SemaphoreSlim schemaMutationGate) : IAsyncDisposable
    {
        private NpgsqlConnection? _lockConnection = lockConnection;

        public async ValueTask DisposeAsync()
        {
            var connection = Interlocked.Exchange(ref _lockConnection, null);
            if (connection is null)
            {
                return;
            }

            try
            {
                await ExecuteAdvisoryLockCommandAsync(connection, "SELECT pg_advisory_unlock(@key);", CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    schemaMutationGate.Release();
                }
            }
        }
    }

    public Task ApplyGlobalSeedSqlAsync(string sql, string? schemaName = null, CancellationToken cancellationToken = default)
        => ApplyGlobalSeedSqlAsync(sql, configureCommand: null, schemaName, cancellationToken);

    public Task ApplyGlobalSeedSqlAsync(
        string sql,
        Action<NpgsqlCommand>? configureCommand,
        string? schemaName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        return RunUnderSchemaMutationLockAsync(
            async () =>
            {
                await using var connection = await GetConnectionAsync(schemaName).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                configureCommand?.Invoke(command);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public async Task<DbUp.Engine.DatabaseUpgradeResult> RunEmbeddedMigrationsUnderLockAsync(
        string schemaName,
        string connectionString,
        System.Reflection.Assembly migrationsAssembly,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(migrationsAssembly);
        RefuseSharedDatabaseMigration(connectionString);

        var connectionStringBuilder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = $"{schemaName},public",
        };

        return await ExecuteUpgradeWithDeadlockRetryAsync(
            RunUnderSchemaMutationLockAsync,
            () =>
            {
                var scriptProvider = CreateEmbeddedMigrationScriptProvider(migrationsAssembly, schemaName);
                var upgrader = DbUp.DeployChanges.To
                    .PostgresqlDatabase(connectionStringBuilder.ToString(), schemaName)
                    .JournalToPostgresqlTable(schemaName, "schema_versions")
                    .WithScripts(scriptProvider)
                    .WithScript(ReplayPreparationScriptName, ReplayPreparationSql)
                    .WithVariable("HonuaSchema", "\"honua\"")
                    .WithTransaction()
                    .Build();
                return upgrader.PerformUpgrade();
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static Honua.Db.Postgres.Features.Infrastructure.Migrations.PostDropRasterPayloadScriptProvider CreateEmbeddedMigrationScriptProvider(
        System.Reflection.Assembly migrationsAssembly,
        string schemaName)
    {
        DbUp.Engine.IScriptProvider embeddedScripts = new DbUp.ScriptProviders.EmbeddedScriptProvider(
            migrationsAssembly,
            static name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase));
        if (string.Equals(schemaName, "public", StringComparison.OrdinalIgnoreCase)
            || string.Equals(schemaName, "honua", StringComparison.OrdinalIgnoreCase))
        {
            embeddedScripts = new Honua.Db.Postgres.Features.Infrastructure.Migrations.FeatureStoreSchemaScriptProvider(embeddedScripts);
        }

        return new Honua.Db.Postgres.Features.Infrastructure.Migrations.PostDropRasterPayloadScriptProvider(
            embeddedScripts,
            "Honua.Server.Migrations.055_SetRasterDataExternalStorage.sql");
    }

    public Task<string> ProvisionODataDatabaseAsync(string seedPath)
        => ProvisionDatabaseAsync(seedPath);

    public async Task<string> ProvisionDatabaseAsync(params string[] seedPaths)
    {
        ArgumentOutOfRangeException.ThrowIfZero(seedPaths.Length);
        // Match the production migration runner and canonical seed. A CI role named
        // honua otherwise resolves "$user",public to the empty honua.features table.
        var connectionString = new NpgsqlConnectionStringBuilder(
            await CreateMigratedDatabaseAsync("odata_pilot").ConfigureAwait(false))
        {
            SearchPath = "public",
        }.ToString();
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(connectionString);
            foreach (var seedPath in seedPaths)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(seedPath);
                await SeedRunner.ApplyAsync(dataSource, seedPath, "honua", profileName: null).ConfigureAwait(false);
            }
            return connectionString;
        }
        catch
        {
            await DropDatabaseAsync(new NpgsqlConnectionStringBuilder(connectionString).Database!).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ExecuteAdvisoryLockCommandAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        _ = cmd.Parameters.AddWithValue("key", Seeding.SeedRunner.SeedApplicationLockKey);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsTransientLockFailure(PostgresException ex)
        => ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure;

    public async Task ResetAsync()
    {
        await ExecuteAsync("""
            DO $$
            DECLARE
                r RECORD;
            BEGIN
                FOR r IN (SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND tablename != 'spatial_ref_sys') LOOP
                    EXECUTE 'TRUNCATE TABLE ' || quote_ident(r.tablename) || ' CASCADE';
                END LOOP;
            END $$;
            """);
    }

    private static string CreateIsolatedIdentifier(string testClassName)
    {
        // PostgreSQL identifiers are limited to 63 bytes. Bound only the readable
        // ASCII prefix so the full random suffix survives without server truncation.
        // "test_" + 25 characters + "_" + 32 GUID characters = 63 bytes.
        var prefix = new string(testClassName
            .Where(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            .Take(25)
            .ToArray());
        return $"test_{prefix}_{Guid.NewGuid():N}".ToLowerInvariant();
    }

    internal static bool ShouldStartContainer([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] string? externalConnectionString)
        => string.IsNullOrWhiteSpace(externalConnectionString);

    private static bool IsTransientDropSchemaFailure(Exception ex)
    {
        return ex is TimeoutException or TaskCanceledException or NpgsqlException;
    }

    internal static async Task ExecuteWithInitializationRetryAsync(
        Func<Task> operation,
        int maxAttempts = InitializationMaxAttempts,
        TimeSpan? baseDelay = null)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var delay = baseDelay ?? TimeSpan.FromMilliseconds(250);
        Exception? lastTransient = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await operation().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsTransientInitializationFailure(ex))
            {
                lastTransient = ex;
                if (attempt == maxAttempts)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(delay.TotalMilliseconds * attempt)).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            $"Failed to initialize PostgreSQL fixture after {maxAttempts} attempts.",
            lastTransient);
    }

    private Task ResetSharedStateAsync() => SharedState.ResetAsync();

    private static bool IsTransientInitializationFailure(Exception ex)
    {
        return ex is TimeoutException or TaskCanceledException or NpgsqlException or SocketException;
    }
}

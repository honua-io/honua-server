// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure;

[Collection("Database")]
public sealed class PostgresMigrationAdvisoryLockConcurrencyTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task RunMigrationsAsync_ConcurrentReplicasOnSameDatabase_SerializesViaAdvisoryLockAndWaitersNoOp()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync(nameof(PostgresMigrationAdvisoryLockConcurrencyTests));
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        try
        {
            var assembly = new InMemoryMigrationAssembly(
                "Honua.Synthetic.Concurrent",
                ("001_create_replicas.sql", "CREATE TABLE public.concurrent_runs (id SERIAL PRIMARY KEY);"),
                ("002_slow_insert.sql", "SELECT pg_sleep(1.0); INSERT INTO public.concurrent_runs DEFAULT VALUES;"));

            var runners = Enumerable.Range(0, 3).Select(_ => CreateRunner()).ToArray();
            var results = await Task.WhenAll(runners.Select(runner => runner.RunMigrationsAsync(connectionString, assembly)));

            results.Should().OnlyContain(result => result.Successful);
            results.Count(result => result.AppliedScripts.Count == 2).Should().Be(1);
            results.Count(result => result.AppliedScripts.Count == 0).Should().Be(2);
            (await QueryScalarLongAsync(connectionString, "SELECT count(*) FROM public.concurrent_runs")).Should().Be(1);
            (await QueryScalarLongAsync(connectionString, "SELECT count(*) FROM public.schema_versions")).Should().Be(2);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    [IntegrationTest]
    public async Task RunMigrationsAsync_TransientTableLockTimeout_RetriesWithBackoffAndSucceeds()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync(nameof(PostgresMigrationAdvisoryLockConcurrencyTests));
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        try
        {
            await ExecuteAsync(connectionString, "CREATE TABLE public.locked_target (id INTEGER PRIMARY KEY);");
            var assembly = new InMemoryMigrationAssembly(
                "Honua.Synthetic.LockTimeout",
                ("001_alter_locked_target.sql",
                    "SET LOCAL lock_timeout = '150ms'; ALTER TABLE public.locked_target ADD COLUMN note TEXT;"));

            await using var blocker = new NpgsqlConnection(connectionString);
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using (var lockCommand = new NpgsqlCommand("LOCK TABLE public.locked_target IN ACCESS EXCLUSIVE MODE;", blocker, transaction))
            {
                _ = await lockCommand.ExecuteNonQueryAsync();
            }

            var migrationTask = CreateRunner().RunMigrationsAsync(connectionString, assembly);
            await Task.Delay(TimeSpan.FromMilliseconds(350));
            await transaction.RollbackAsync();

            var result = await migrationTask;
            result.Successful.Should().BeTrue($"migration should retry after transient 55P03: {result.ErrorMessage}");
            result.AppliedScripts.Should().ContainSingle();
            (await QueryScalarLongAsync(connectionString, "SELECT count(*) FROM public.schema_versions")).Should().Be(1);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    [IntegrationTest]
    public async Task RunMigrationsAsync_AdvisoryLockHeld_CancelsPromptlyAndTimesOutCleanly()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync(nameof(PostgresMigrationAdvisoryLockConcurrencyTests));
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        try
        {
            var assembly = new InMemoryMigrationAssembly(
                "Honua.Synthetic.LockHold",
                ("001_create_locked.sql", "CREATE TABLE public.after_lock (id INTEGER PRIMARY KEY);"));

            await using (var holder = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
            {
                ApplicationName = "honua-stale-rollback-holder"
            }.ConnectionString))
            {
                await holder.OpenAsync();
                var holderPid = holder.ProcessID;
                await SetAdvisoryLockAsync(holder, "SELECT pg_advisory_lock(@lock_key);");

                await AssertCancelledWhileBlockedAsync(connectionString, assembly);
                await AssertBoundedTimeoutWhileBlockedAsync(connectionString, assembly, holderPid);

                await SetAdvisoryLockAsync(holder, "SELECT pg_advisory_unlock(@lock_key);");
            }

            var recovered = await CreateRunner().RunMigrationsAsync(connectionString, assembly);
            recovered.Successful.Should().BeTrue(recovered.ErrorMessage);
            recovered.AppliedScripts.Should().ContainSingle();
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private static async Task AssertCancelledWhileBlockedAsync(string connectionString, InMemoryMigrationAssembly assembly)
    {
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var cancelWatch = Stopwatch.StartNew();
        Func<Task> cancelledRun = () => CreateRunner().RunMigrationsAsync(connectionString, assembly, cancelCts.Token);
        await cancelledRun.Should().ThrowAsync<OperationCanceledException>();
        cancelWatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    private static async Task AssertBoundedTimeoutWhileBlockedAsync(
        string connectionString,
        InMemoryMigrationAssembly assembly,
        int holderPid)
    {
        var shortTimeoutRunner = CreateRunner(lockWaitTimeout: TimeSpan.FromMilliseconds(300));
        var timeoutWatch = Stopwatch.StartNew();
        var timedOut = await shortTimeoutRunner.RunMigrationsAsync(connectionString, assembly);
        timeoutWatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        timedOut.Successful.Should().BeFalse();
        timedOut.Error.Should().BeOfType<MigrationAdvisoryLockTimeoutException>();
        timedOut.ErrorMessage.Should().Contain("migration lock")
            .And.Contain($"pid={holderPid}")
            .And.Contain("honua-stale-rollback-holder")
            .And.NotContain("pg_advisory_lock");
    }

    private static PostgresDatabaseMigrationRunner CreateRunner(TimeSpan? lockWaitTimeout = null)
    {
        var manifest = new PostgresCoreSchemaMigrationManifest(
            applicationMigrationAssemblyName: "Honua.Server",
            metadataV2SnapshotMigration: "031_CreateMetadataV2Snapshot.sql",
            metadataV2ReleasePackagesMigration: "034_CreateMetadataV2ReleasePackages.sql",
            rasterExternalStorageMigration: "011_CreateRasterExternalStorage.sql",
            sensorThingsMigration: "020_CreateSensorThings.sql",
            rasterOverviewsMigration: "021_CreateRasterOverviews.sql",
            rasterFootprintsMigration: "022_CreateRasterFootprints.sql",
            configuredSchemaAdoptionMigration: "099_AdoptConfiguredSchema.sql",
            governedLineageMigration: "100_CreateGovernedLineage.sql");
        return new PostgresDatabaseMigrationRunner(Substitute.For<IDatabaseSchemaGuard>(), manifest)
        {
            LockWaitTimeout = lockWaitTimeout ?? TimeSpan.FromSeconds(30),
        };
    }

    private static async Task SetAdvisoryLockAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        _ = command.Parameters.AddWithValue("lock_key", PostgresDatabaseMigrationRunner.MigrationLockKey);
        _ = await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> QueryScalarLongAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}

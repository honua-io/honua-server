// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Server.Features.Geoprocessing.ProcessRelease;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Tests.Features.Geoprocessing;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
[Collection("Database.CoreFeatureStore")]
public sealed class PostgresGpProcessReleaseStoreLeaseTests(DatabaseFixtureAdapter fixture)
{
    [IntegrationTest]
    public async Task StoreOperations_DisposeWrappedConnectionLease_ReleasingConcurrencySlot()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresGpProcessReleaseStoreLeaseTests));
        try
        {
            await ApplyMigrationAsync(schema);
            var provider = new LeaseTrackingConnectionProvider(fixture.DataSource);
            var services = new ServiceCollection();
            services.AddSingleton<IAdoNetDatabaseConnectionProvider>(provider);
            await using var serviceProvider = services.BuildServiceProvider();

            var store = new PostgresGpProcessReleaseStore(
                serviceProvider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                schema);

            _ = await store.GetReleaseAsync("sha256:missing");
            _ = await store.ListReleasesAsync(null);
            _ = await store.GetBindingAsync("missing-process");
            _ = await store.ListBindingsAsync();

            provider.ActiveLeases.Should().Be(0, "every operation must dispose its NpgsqlConnectionLease");
            provider.ReleasedLeases.Should().Be(4, "each of the 4 operations must invoke the wrapper release callback");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private const string LegacyV2Digest = "sha256:c65ced3800000000000000000000000000000000000000000000000000000000";

    private const string LegacyV2LockJson = """
        {
          "artifacts": [{"name": "hillshade.tif", "sha256": "sha256:1111111111111111111111111111111111111111111111111111111111111111", "sizeBytes": 1024}],
          "compatibility": {"serverContractVersion": {"maximum": 1, "minimum": 1}},
          "configurationReferences": [],
          "dependencyLock": {"path": "requirements.lock", "sha256": "sha256:2222222222222222222222222222222222222222222222222222222222222222"},
          "generatedAt": "2026-12-11T00:00:00Z",
          "managedPack": {
            "admissionLimits": {"estimatedSecondsPerTile": 0.35, "fixedStartupOverheadSeconds": 180, "maxAoiAreaKm2": 500, "maxEstimatedTiles": 256, "pixelResolutionM": 10, "requiredStacItemCount": 2, "tileSizePx": 512},
            "executionMode": "baked-pack",
            "gpuResources": {"gpuCount": 1, "maxRetryAttempts": 2, "maxTimeoutSeconds": 1800, "memoryMib": 14336, "shmMib": 8192, "vcpus": 4},
            "protocolMetadata": {"ogcProcessId": "honua.gpu.raster_ops"},
            "runtimeProfile": "gpu-nvidia"
          },
          "process": {
            "contract": {"inputSchemaSha256": "sha256:3333333333333333333333333333333333333333333333333333333333333333", "outputSchemaSha256": "sha256:4444444444444444444444444444444444444444444444444444444444444444"},
            "entrypoint": "packs.gpu_raster_ops.tool:execute",
            "name": "gpu-raster-ops",
            "runtime": "python",
            "version": "0.2.0"
          },
          "runtimeImage": {
            "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "reference": "123456789012.dkr.ecr.us-west-2.amazonaws.com/honua-worker-nvidia-geoai@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
          },
          "schema": "honua.gp-process-release-lock/v2",
          "source": {"descriptorPath": "packs/gpu_raster_ops/pack.yaml", "repository": "honua-io/honua-nvidia-packs", "sha": "e2f4fc575711fd6ed2c84bc2ab7e2926d6395286"},
          "targets": [{"jobDefinitionName": "honua-gpu", "kind": "aws-batch", "workerImageDigest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}],
          "validation": {"receipts": [{"name": "gpu-smoke", "sha256": "sha256:5555555555555555555555555555555555555555555555555555555555555555", "status": "pass"}]},
          "workflowVersion": "1.0.0"
        }
        """;

    [IntegrationTest]
    public async Task ReadReleases_LegacyV2IntegerSpelling_LoadsWithStoredDigest()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ReadReleases_LegacyV2IntegerSpelling_LoadsWithStoredDigest));
        try
        {
            await ApplyMigrationAsync(schema);
            await InsertReleaseAsync(schema, LegacyV2Digest, LegacyV2LockJson);

            var services = new ServiceCollection();
            services.AddSingleton<IAdoNetDatabaseConnectionProvider>(new LeaseTrackingConnectionProvider(fixture.DataSource));
            await using var serviceProvider = services.BuildServiceProvider();
            var store = new PostgresGpProcessReleaseStore(
                serviceProvider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                schema);

            var single = await store.GetReleaseAsync(LegacyV2Digest);
            var listed = await store.ListReleasesAsync("gpu-raster-ops");

            single.Should().NotBeNull();
            single!.Digest.Should().Be(LegacyV2Digest);
            single.Lock.ManagedPack!.AdmissionLimits.MaxAoiAreaKm2.Should().Be(500.0);
            single.Lock.ManagedPack.AdmissionLimits.FixedStartupOverheadSeconds.Should().Be(180.0);
            single.Lock.ManagedPack.AdmissionLimits.PixelResolutionM.Should().Be(10.0);
            listed.Should().ContainSingle(record => record.Digest == LegacyV2Digest);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task InsertReleaseAsync(string schema, string digest, string lockJson)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var insert = new NpgsqlCommand(
            $"""
            INSERT INTO "{schema}".gp_process_release (lock_digest, process_name, process_version, lock_document, published_by, published_at)
            VALUES (@digest, 'gpu-raster-ops', '0.2.0', @lock, 'tester', NOW())
            """,
            connection);
        insert.Parameters.AddWithValue("@digest", digest);
        insert.Parameters.Add(new NpgsqlParameter("@lock", NpgsqlDbType.Jsonb) { Value = lockJson });
        await insert.ExecuteNonQueryAsync();
    }

    private async Task ApplyMigrationAsync(string schema)
    {
        var assembly = typeof(Program).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith("131_CreateGpProcessReleases.sql", StringComparison.Ordinal));
        await using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        var sql = (await reader.ReadToEndAsync()).Replace("$HonuaSchema$", $"\"{schema}\"", StringComparison.Ordinal);
        await fixture.ExecuteAsync(sql);
    }

    private sealed class LeaseTrackingConnectionProvider(NpgsqlDataSource dataSource) : IAdoNetDatabaseConnectionProvider
    {
        private int _activeLeases;
        private int _releasedLeases;
        public int ActiveLeases => Volatile.Read(ref _activeLeases);
        public int ReleasedLeases => Volatile.Read(ref _releasedLeases);
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            Interlocked.Increment(ref _activeLeases);
            return new SemaphoreReleasingConnection(connection, () =>
            {
                connection.State.Should().Be(ConnectionState.Closed);
                Interlocked.Decrement(ref _activeLeases);
                Interlocked.Increment(ref _releasedLeases);
            });
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            return (connection, await connection.BeginTransactionAsync(isolationLevel, cancellationToken));
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default) => operation();
    }
}

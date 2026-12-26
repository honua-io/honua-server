// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Metadata;

[Collection("Database")]
public sealed class PostgresMetadataV2GraphCacheTests(PostgresFixture fixture, ITestOutputHelper output)
{
    private const string Environment = "Test";

    [IntegrationTest]
    public async Task CachedProvider_RepeatedReads_ServeOneSnapshot_AndSaveInvalidates()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphCacheTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            var connectionProvider = new TestConnectionProvider(fixture.DataSource, schema);
            var cache = new MetadataV2GraphSnapshotCache(
                Options.Create(new CacheOptions { MetadataGraphCacheEnabled = true, MetadataGraphTtlSeconds = 3600 }));

            // Read surface: the store wired to invalidate the shared cache on write.
            var store = new PostgresMetadataV2GraphStore(
                connectionProvider,
                Environment,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schema,
                cache);
            var provider = new CachingMetadataV2GraphProvider(store, cache, Environment);

            // A second store WITHOUT the invalidator simulates a mutation from another node — it
            // updates the database but does not touch this node's in-process cache.
            var otherNodeStore = new PostgresMetadataV2GraphStore(
                connectionProvider,
                Environment,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schema);

            var snap1 = await store.SaveAsync(BuildGraph(revision: 1, serviceCount: 3), expectedEtag: null);

            // First read materializes and caches the snapshot.
            (await provider.GetCurrentAsync()).Graph.Revision.Should().Be(1);

            // Out-of-band mutation (another node) advances the database to revision 2 but leaves this
            // node's cache untouched — the cached read must still return revision 1 within the TTL.
            var snap2 = await otherNodeStore.SaveAsync(BuildGraph(revision: 2, serviceCount: 3), expectedEtag: snap1.Etag);
            (await provider.GetCurrentAsync()).Graph.Revision.Should()
                .Be(1, "reads are served from the per-instance cache until the TTL expires or a local write invalidates");

            // A write through the invalidator-wired store (the canonical SaveAsync seam) drops the
            // cache so the very next read observes the fresh catalog immediately.
            await store.SaveAsync(BuildGraph(revision: 3, serviceCount: 3), expectedEtag: snap2.Etag);
            (await provider.GetCurrentAsync()).Graph.Revision.Should()
                .Be(3, "SaveAsync must invalidate the snapshot cache so read surfaces never serve a stale catalog after a local write");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GenerationKeyedProvider_PublishOnInstanceA_ReadOnInstanceB_SeesNewServiceOnceGenerationIsPolled()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphCacheTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await CoreMigrationTestFixture.ApplyConfigurationGenerationAsync(fixture, schema);
            var connectionProvider = new TestConnectionProvider(fixture.DataSource, schema);

            // Two tasks with no broadcast between them: each owns its cache and invalidates only itself.
            var cacheA = new MetadataV2GraphSnapshotCache(
                Options.Create(new CacheOptions { MetadataGraphCacheEnabled = true, MetadataGraphTtlSeconds = 3600 }));
            var cacheB = new MetadataV2GraphSnapshotCache(
                Options.Create(new CacheOptions { MetadataGraphCacheEnabled = true, MetadataGraphTtlSeconds = 3600 }));
            PostgresMetadataV2GraphStore StoreFor(MetadataV2GraphSnapshotCache cache) => new(
                connectionProvider,
                Environment,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schema,
                cache);
            await using var servicesOnB = new ServiceCollection()
                .AddTransient(_ => StoreFor(cacheB))
                .BuildServiceProvider();
            var polledOnB = new PolledGeneration(fixture.DataSource, schema);
            CachingMetadataV2GraphProvider RequestOnB() => new(StoreFor(cacheB), cacheB, new MetadataV2GraphCacheConfiguration
            {
                Environment = Environment,
                LoadScopeFactory = servicesOnB.GetRequiredService<IServiceScopeFactory>(),
                ResolveLoader = static scope => scope.GetRequiredService<PostgresMetadataV2GraphStore>(),
                GenerationSource = polledOnB,
            });

            var storeA = StoreFor(cacheA);
            var initial = await storeA.SaveAsync(BuildGraph(revision: 1, serviceCount: 1), expectedEtag: null);
            await polledOnB.PollAsync();
            (await RequestOnB().GetCurrentAsync()).FindService("Service 1").Should().BeNull();

            await storeA.SaveAsync(BuildGraph(revision: 2, serviceCount: 2), expectedEtag: initial.Etag);

            (await RequestOnB().GetCurrentAsync()).FindService("Service 1").Should()
                .BeNull("a read uses the generation task B last polled and does not ask the database");

            await polledOnB.PollAsync();
            (await RequestOnB().GetCurrentAsync()).FindService("Service 1").Should()
                .NotBeNull("the first read after task B polls the advanced generation reloads the catalog");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GenerationKeyedProvider_WhenMetadataIsLoadedBySql_PicksUpChangeAndRefusesStaleWrite()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphCacheTests));
        try
        {
            var (store, services, polled, provider) = await CreatePolledProviderAsync(schema);
            await using var _ = services;

            var initial = await store.SaveAsync(BuildGraph(revision: 1, serviceCount: 1), expectedEtag: null);
            await polled.PollAsync();
            (await provider.GetCurrentAsync()).FindService("Service 1").Should().BeNull();

            var sqlJson = System.Text.Json.JsonSerializer.Serialize(
                BuildGraph(revision: 1, serviceCount: 2), MetadataV2JsonContext.Default.MetadataV2Graph);
            await ExecuteSqlMetadataUpdateAsync(schema, sqlJson, "\"sql-loaded\"");

            var staleSave = () => store.SaveAsync(BuildGraph(revision: 2, serviceCount: 1), expectedEtag: initial.Etag);
            await staleSave.Should().ThrowAsync<MetadataV2GraphConcurrencyException>();

            await polled.PollAsync();
            (await provider.GetCurrentAsync()).FindService("Service 1").Should()
                .NotBeNull("SQL-loaded metadata must survive stale writers and appear on the next generation poll");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task<(PostgresMetadataV2GraphStore Store, ServiceProvider Services, PolledGeneration Polled, CachingMetadataV2GraphProvider Provider)>
        CreatePolledProviderAsync(string schema)
    {
        await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
        await CoreMigrationTestFixture.ApplyConfigurationGenerationAsync(fixture, schema);
        var connectionProvider = new TestConnectionProvider(fixture.DataSource, schema);
        var cache = new MetadataV2GraphSnapshotCache(
            Options.Create(new CacheOptions { MetadataGraphCacheEnabled = true, MetadataGraphTtlSeconds = 3600 }));
        var store = new PostgresMetadataV2GraphStore(
            connectionProvider, Environment, FixtureBypassDatabaseSchemaGuard.Instance, schema, cache);
        var services = new ServiceCollection()
            .AddTransient(_ => new PostgresMetadataV2GraphStore(
                connectionProvider, Environment, FixtureBypassDatabaseSchemaGuard.Instance, schema, cache))
            .BuildServiceProvider();
        var polled = new PolledGeneration(fixture.DataSource, schema);
        var provider = new CachingMetadataV2GraphProvider(store, cache, new MetadataV2GraphCacheConfiguration
        {
            Environment = Environment,
            LoadScopeFactory = services.GetRequiredService<IServiceScopeFactory>(),
            ResolveLoader = static scope => scope.GetRequiredService<PostgresMetadataV2GraphStore>(),
            GenerationSource = polled,
        });
        return (store, services, polled, provider);
    }

    private async Task ExecuteSqlMetadataUpdateAsync(string schema, string documentJson, string etag)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE "{schema}".metadata_v2_snapshots
            SET document = @doc::jsonb, etag = @etag, generated_at = NOW()
            WHERE environment = @env AND revision = 1;
            UPDATE "{schema}".metadata_v2_current
            SET etag = @etag, activated_at = NOW()
            WHERE environment = @env;
            """;
        command.Parameters.AddWithValue("doc", documentJson);
        command.Parameters.AddWithValue("etag", etag);
        command.Parameters.AddWithValue("env", Environment);
        await command.ExecuteNonQueryAsync();
    }

    [IntegrationTest]
    public async Task CachedProvider_IsFasterThanPerCallStoreReads()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphCacheTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            var connectionProvider = new TestConnectionProvider(fixture.DataSource, schema);
            var seedStore = new PostgresMetadataV2GraphStore(
                connectionProvider,
                Environment,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schema);
            await seedStore.SaveAsync(BuildGraph(revision: 1, serviceCount: 60), expectedEtag: null);

            const int iterations = 200;

            // Baseline: a fresh scoped store per call (what happens today — every request/tool call
            // resolves a new scoped store that re-reads the full catalog document + deserializes).
            var uncached = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                var perCallStore = new PostgresMetadataV2GraphStore(
                    connectionProvider,
                    Environment,
                    FixtureBypassDatabaseSchemaGuard.Instance,
                    schema);
                _ = await perCallStore.GetCurrentAsync();
            }

            uncached.Stop();

            // Cached: one materialization, then in-process object-reference hits.
            var cache = new MetadataV2GraphSnapshotCache(
                Options.Create(new CacheOptions { MetadataGraphCacheEnabled = true, MetadataGraphTtlSeconds = 3600 }));
            var provider = new CachingMetadataV2GraphProvider(
                new PostgresMetadataV2GraphStore(
                    connectionProvider,
                    Environment,
                    FixtureBypassDatabaseSchemaGuard.Instance,
                    schema,
                    cache),
                cache,
                Environment);

            var cached = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                _ = await provider.GetCurrentAsync();
            }

            cached.Stop();

            var uncachedPerCall = uncached.Elapsed.TotalMilliseconds / iterations;
            var cachedPerCall = cached.Elapsed.TotalMilliseconds / iterations;
            output.WriteLine($"Metadata v2 GetCurrentAsync x{iterations} (60-service catalog):");
            output.WriteLine($"  uncached (per-call store read): {uncached.Elapsed.TotalMilliseconds:F1} ms total, {uncachedPerCall:F3} ms/call");
            output.WriteLine($"  cached   (decorator):           {cached.Elapsed.TotalMilliseconds:F1} ms total, {cachedPerCall:F3} ms/call");
            output.WriteLine($"  speedup: {uncached.Elapsed.TotalMilliseconds / Math.Max(cached.Elapsed.TotalMilliseconds, 0.001):F1}x");

            cached.Elapsed.Should().BeLessThan(uncached.Elapsed,
                "the in-process snapshot cache must remove the per-call catalog read+deserialize from the hot path");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static MetadataV2Graph BuildGraph(long revision, int serviceCount)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .WithEnvironment(Environment)
            .WithRevision(revision)
            .AddConnection("conn-1", "Primary");

        for (var i = 0; i < serviceCount; i++)
        {
            var resourceId = $"res-{i}";
            var bindingId = $"sb-{i}";
            var serviceId = $"svc-{i}";
            builder
                .AddResource(resourceId, $"Resource {i}")
                .AddStorageBinding(bindingId, resourceId, locator: $"public.layer_{i}", connectionId: "conn-1", storageLayerId: i)
                .AddService(serviceId, $"Service {i}", route: $"service-{i}", protocols: ["ogc-api-features"])
                .AddPublication($"pub-{i}", serviceId, resourceId, storageBindingId: bindingId, layerIndex: 0);
        }

        return builder.Build();
    }

    private sealed class TestConnectionProvider(NpgsqlDataSource dataSource, string schemaName) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET search_path TO \"{schemaName}\", public;";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return conn;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var conn = await OpenConnectionAsync(cancellationToken);
            try
            {
                var tx = await conn.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (conn, tx);
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
            => operation();
    }

    private sealed class PolledGeneration(NpgsqlDataSource dataSource, string schemaName) : IConfigurationGenerationSource
    {
        private long _observed;

        public async Task PollAsync()
        {
            await using var connection = await dataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT generation FROM \"{schemaName}\".configuration_generation WHERE singleton";
            Interlocked.Exchange(ref _observed, (long)(await command.ExecuteScalarAsync())!);
        }

        public Task<long> GetGenerationAsync(CancellationToken cancellationToken)
            => Task.FromResult(Interlocked.Read(ref _observed));
    }
}

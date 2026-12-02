// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Metadata;

[Collection("Database")]
public sealed class PostgresMetadataV2RevisionConvergenceTests(PostgresFixture fixture)
{
    private const string EnvironmentName = "ha-listen-notify";

    [IntegrationTest]
    public async Task SaveAsync_OnInstanceA_ConvergesCachedInstanceBWithinOneSecondWithoutTtlExpiry()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2RevisionConvergenceTests));
        try
        {
            var harness = await CreateReplicaPairAsync(schema);
            var initial = await harness.StoreA.SaveAsync(BuildGraph(1, 1), expectedEtag: null);
            (await harness.ProviderB.GetCurrentAsync()).FindService("Service 1").Should().BeNull();

            await RunWithListenerAsync(harness, null, async listener =>
            {
                listener.IsConnected.Should().BeTrue();
                var watch = Stopwatch.StartNew();
                _ = await harness.StoreA.SaveAsync(BuildGraph(2, 2), expectedEtag: initial.Etag);
                await WaitForConditionAsync(
                    async () =>
                    {
                        var snap = await harness.ProviderB.GetCurrentAsync();
                        return snap.Graph.Revision == 2 && snap.FindService("Service 1") is not null;
                    },
                    TimeSpan.FromSeconds(1));
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            });
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ActivateRevisionAsync_ForwardAndRollback_ConvergesCachedInstanceBWithinOneSecond()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2RevisionConvergenceTests));
        try
        {
            var harness = await CreateReplicaPairAsync(schema);
            var rev1 = await harness.StoreA.SaveAsync(BuildGraph(1, 1), expectedEtag: null);
            (await harness.ProviderB.GetCurrentAsync()).Graph.Revision.Should().Be(1);

            await RunWithListenerAsync(harness, null, async listener =>
            {
                listener.IsConnected.Should().BeTrue();
                var staged = await harness.StoreA.StageAsync(BuildGraph(2, 2));
                await Task.Delay(TimeSpan.FromMilliseconds(150));
                (await harness.ProviderB.GetCurrentAsync()).Graph.Revision.Should().Be(1);

                var rev2 = await harness.StoreA.ActivateRevisionAsync(staged.Graph.Revision, rev1.Etag);
                await WaitForRevisionAsync(harness.ProviderB, rev2.Graph.Revision, TimeSpan.FromSeconds(1));

                _ = await harness.StoreA.ActivateRevisionAsync(rev1.Graph.Revision, rev2.Etag);
                await WaitForRevisionAsync(harness.ProviderB, 1, TimeSpan.FromSeconds(1));
            });
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task RapidBurstPublishes_CoalescesReloadsToAtMostOneInFlightPerReplica()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2RevisionConvergenceTests));
        try
        {
            var harness = await CreateReplicaPairAsync(schema);
            var latest = await harness.StoreA.SaveAsync(BuildGraph(1, 1), expectedEtag: null);
            var tracker = new GatedReloadTracker(harness);

            // Start LISTEN before warming cache B so the initial subscription catch-up observes an empty slot.
            await RunWithListenerAsync(harness, tracker.LoadAsync, async listener =>
            {
                listener.IsConnected.Should().BeTrue();
                (await harness.ProviderB.GetCurrentAsync()).Graph.Revision.Should().Be(1);

                latest = await harness.StoreA.SaveAsync(BuildGraph(2, 2), expectedEtag: latest.Etag);
                await tracker.FirstLoadStarted.WaitAsync(TimeSpan.FromSeconds(5));

                for (var rev = 3; rev <= 8; rev++)
                {
                    latest = await harness.StoreA.SaveAsync(BuildGraph(rev, rev), expectedEtag: latest.Etag);
                }

                tracker.ReleaseFirstLoad();
                await WaitForRevisionAsync(harness.ProviderB, 8, TimeSpan.FromSeconds(5));
                tracker.MaxInFlight.Should().Be(1);
                tracker.TotalLoads.Should().BeLessThanOrEqualTo(2);
            });
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task InitialListenConnect_WhenPublishOccurredBeforeSubscription_CatchesUpImmediately()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2RevisionConvergenceTests));
        try
        {
            var harness = await CreateReplicaPairAsync(schema);
            var rev1 = await harness.StoreA.SaveAsync(BuildGraph(1, 1), expectedEtag: null);
            (await harness.ProviderB.GetCurrentAsync()).Graph.Revision.Should().Be(1);

            // Commit rev 2 BEFORE listener B subscribes; first LISTEN connect must catch up cache B.
            _ = await harness.StoreA.SaveAsync(BuildGraph(2, 2), expectedEtag: rev1.Etag);

            await RunWithListenerAsync(harness, null, async listener =>
            {
                listener.Reconnects.Should().Be(0);
                await WaitForRevisionAsync(harness.ProviderB, 2, TimeSpan.FromSeconds(2));
            });
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ListenerConnectionDrop_ReconnectsWithBackoffAndConvergesMissedRevision()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2RevisionConvergenceTests));
        try
        {
            var harness = await CreateReplicaPairAsync(schema);
            var rev1 = await harness.StoreA.SaveAsync(BuildGraph(1, 1), expectedEtag: null);
            (await harness.ProviderB.GetCurrentAsync()).Graph.Revision.Should().Be(1);

            await RunWithListenerAsync(harness, null, async listener =>
            {
                listener.ProcessId.Should().BeGreaterThan(0);
                await TerminateBackendAsync(listener.ProcessId);
                _ = await harness.StoreA.SaveAsync(BuildGraph(2, 2), expectedEtag: rev1.Etag);

                await WaitForConditionAsync(
                    async () => listener.Reconnects >= 1
                        && listener.IsConnected
                        && (await harness.ProviderB.GetCurrentAsync()).Graph.Revision == 2,
                    TimeSpan.FromSeconds(5));
            });
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task<ReplicaPairHarness> CreateReplicaPairAsync(string schema)
    {
        await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
        var connectionProvider = new PostgresMetadataV2GraphCacheTests.TestConnectionProvider(fixture.DataSource, schema);
        var cacheA = CreateLongTtlCache();
        var cacheB = CreateLongTtlCache();
        var storeA = CreateStore(connectionProvider, schema, cacheA);
        var providerB = new CachingMetadataV2GraphProvider(
            CreateStore(connectionProvider, schema, cacheB),
            cacheB,
            EnvironmentName);
        return new ReplicaPairHarness
        {
            Schema = schema,
            ConnectionProvider = connectionProvider,
            StoreA = storeA,
            CacheB = cacheB,
            ProviderB = providerB,
        };
    }

    private async Task RunWithListenerAsync(
        ReplicaPairHarness harness,
        Func<CancellationToken, ValueTask<MetadataV2GraphSnapshot>>? customLoader,
        Func<PostgresMetadataV2RevisionListener, Task> body)
    {
        var loader = customLoader ?? (ct => CreateStore(harness.ConnectionProvider, harness.Schema, harness.CacheB).GetCurrentAsync(ct));
        var scope = new MetadataV2RevisionScope(harness.Schema, EnvironmentName);
        using var coalescer = new MetadataV2RevisionRefreshCoalescer(harness.CacheB, scope, loader);
        var options = new PostgresMetadataV2RevisionListenerOptions
        {
            ReconnectBaseDelay = TimeSpan.FromMilliseconds(50),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(200),
        };
        await using var listener = PostgresMetadataV2RevisionListener.Create(fixture.ConnectionString, coalescer, options);
        using var stopCts = new CancellationTokenSource();
        var listenerTask = listener.RunAsync(stopCts.Token);
        try
        {
            await listener.InitialConnectedTask.WaitAsync(TimeSpan.FromSeconds(5));
            await body(listener);
        }
        finally
        {
            await stopCts.CancelAsync();
            await listenerTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        listener.IsConnected.Should().BeFalse();
    }

    private async Task TerminateBackendAsync(int processId)
    {
        await using var admin = await fixture.DataSource.OpenConnectionAsync();
        await using var terminate = new NpgsqlCommand("SELECT pg_terminate_backend(@pid);", admin);
        _ = terminate.Parameters.AddWithValue("pid", processId);
        _ = await terminate.ExecuteScalarAsync();
    }

    private static Task WaitForRevisionAsync(CachingMetadataV2GraphProvider provider, long revision, TimeSpan timeout)
        => WaitForConditionAsync(async () => (await provider.GetCurrentAsync()).Graph.Revision == revision, timeout);

    private static MetadataV2GraphSnapshotCache CreateLongTtlCache()
        => new(Options.Create(new CacheOptions
        {
            MetadataGraphCacheEnabled = true,
            MetadataGraphTtlSeconds = 3600,
        }));

    private static PostgresMetadataV2GraphStore CreateStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string schema,
        MetadataV2GraphSnapshotCache cache)
        => new(connectionProvider, EnvironmentName, FixtureBypassDatabaseSchemaGuard.Instance, schema, cache);

    private static MetadataV2Graph BuildGraph(long revision, int serviceCount)
        => PostgresMetadataV2GraphCacheTests.BuildGraph(revision, serviceCount, EnvironmentName);

    private static async Task WaitForConditionAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(20);
        }

        (await predicate()).Should().BeTrue($"condition did not become true within {timeout.TotalMilliseconds:F0} ms");
    }

    private sealed record ReplicaPairHarness
    {
        public required string Schema { get; init; }

        public required IAdoNetDatabaseConnectionProvider ConnectionProvider { get; init; }

        public required PostgresMetadataV2GraphStore StoreA { get; init; }

        public required MetadataV2GraphSnapshotCache CacheB { get; init; }

        public required CachingMetadataV2GraphProvider ProviderB { get; init; }
    }

    private sealed class GatedReloadTracker(ReplicaPairHarness harness)
    {
        private readonly TaskCompletionSource _firstLoadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;
        private int _maxInFlight;
        private int _totalLoads;

        public Task FirstLoadStarted => _firstLoadStarted.Task;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public int TotalLoads => Volatile.Read(ref _totalLoads);

        public void ReleaseFirstLoad() => _releaseFirstLoad.TrySetResult();

        public async ValueTask<MetadataV2GraphSnapshot> LoadAsync(CancellationToken ct)
        {
            RecordPeakConcurrency(Interlocked.Increment(ref _inFlight));
            var loadIndex = Interlocked.Increment(ref _totalLoads);
            try
            {
                if (loadIndex == 1)
                {
                    _firstLoadStarted.TrySetResult();
                    await _releaseFirstLoad.Task.WaitAsync(ct);
                }

                return await CreateStore(harness.ConnectionProvider, harness.Schema, harness.CacheB).GetCurrentAsync(ct);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private void RecordPeakConcurrency(int active)
        {
            while (true)
            {
                var observed = Volatile.Read(ref _maxInFlight);
                if (active <= observed || Interlocked.CompareExchange(ref _maxInFlight, active, observed) == observed)
                {
                    return;
                }
            }
        }
    }
}

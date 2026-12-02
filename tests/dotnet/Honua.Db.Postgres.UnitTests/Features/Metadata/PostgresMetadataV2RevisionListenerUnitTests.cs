// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.UnitTests.Features.Metadata;

[Protocol(TestProtocols.TestQuality)]
public sealed class PostgresMetadataV2RevisionListenerUnitTests
{
    private static readonly MetadataV2RevisionScope Scope = new("honua", "default");

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Notification_FormatAndTryParse_RoundTripsPublishAndActivation()
    {
        var snap = BuildSnapshot(revision: 7, etag: "etag-7");
        var publishPayload = MetadataV2RevisionNotification.ForPublish(snap, Scope).FormatPayload();
        var activatePayload = MetadataV2RevisionNotification.ForActivation(snap, Scope).FormatPayload();

        var parsedPublish = MetadataV2RevisionNotification.ParseOrNull(publishPayload);
        parsedPublish.Should().NotBeNull();
        parsedPublish!.Revision.Should().Be(7);
        parsedPublish.Kind.Should().Be(MetadataV2RevisionChangeKind.Publish);
        parsedPublish.Etag.Should().Be("etag-7");
        parsedPublish.Scope.Should().Be(Scope);

        var parsedActivate = MetadataV2RevisionNotification.ParseOrNull(activatePayload);
        parsedActivate.Should().NotBeNull();
        parsedActivate!.Revision.Should().Be(7);
        parsedActivate.Kind.Should().Be(MetadataV2RevisionChangeKind.Activate);
        parsedActivate.Etag.Should().Be("etag-7");
        parsedActivate.Scope.Should().Be(Scope);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Notification_TryParse_SupportsBareRevisionAndRejectsInvalidPayloads()
    {
        var bare = MetadataV2RevisionNotification.ParseOrNull("42");
        bare.Should().NotBeNull();
        bare!.Revision.Should().Be(42);
        bare.Scope.Should().BeNull();
        bare.MatchesScope(Scope).Should().BeTrue();

        MetadataV2RevisionNotification.ParseOrNull(null).Should().BeNull();
        MetadataV2RevisionNotification.ParseOrNull("").Should().BeNull();
        MetadataV2RevisionNotification.ParseOrNull("0").Should().BeNull();
        MetadataV2RevisionNotification.ParseOrNull("-5").Should().BeNull();
        MetadataV2RevisionNotification.ParseOrNull("not-a-number").Should().BeNull();
        MetadataV2RevisionNotification.ParseOrNull("42|X|etag|honua|default").Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Notification_RequiresRefresh_HandlesAdvanceDuplicateAndActivationRollback()
    {
        var cached = BuildSnapshot(revision: 5, etag: "etag-5");

        MetadataV2RevisionNotification.ForPublish(BuildSnapshot(6, "etag-6"), Scope)
            .RequiresRefresh(cached).Should().BeTrue();
        MetadataV2RevisionNotification.ForPublish(BuildSnapshot(5, "etag-5"), Scope)
            .RequiresRefresh(cached).Should().BeFalse();
        MetadataV2RevisionNotification.ForPublish(BuildSnapshot(4, "etag-4"), Scope)
            .RequiresRefresh(cached).Should().BeFalse();

        // Activating an earlier retained revision changes the active ETag and must trigger a refresh.
        MetadataV2RevisionNotification.ForActivation(BuildSnapshot(3, "etag-3"), Scope)
            .RequiresRefresh(cached).Should().BeTrue();
        MetadataV2RevisionNotification.ForActivation(BuildSnapshot(5, "etag-5"), Scope)
            .RequiresRefresh(cached).Should().BeFalse();
        MetadataV2RevisionNotification.ForPublish(BuildSnapshot(6, "etag-6"), Scope)
            .RequiresRefresh(null).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coalescer_RapidBurstWhileReloadInFlight_RunsAtMostOneInFlightReloadAndConverges()
    {
        var cache = CreateCache();
        _ = await cache.GetOrLoadAsync(Scope.Environment, _ => ValueTask.FromResult(BuildSnapshot(1, "etag-1")));
        var probe = new BurstReloadProbe();
        using var coalescer = new MetadataV2RevisionRefreshCoalescer(cache, Scope, probe.LoadAsync);
        using var cts = new CancellationTokenSource();
        var runTask = coalescer.RunAsync(cts.Token);

        coalescer.EnqueueNotification(MetadataV2RevisionNotification.ForPublish(BuildSnapshot(2, "etag-2"), Scope));
        await probe.FirstLoadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        for (var rev = 3; rev <= 21; rev++)
        {
            coalescer.EnqueueNotification(
                MetadataV2RevisionNotification.ForPublish(BuildSnapshot(rev, $"etag-{rev}"), Scope));
        }

        probe.ReleaseFirstLoad();
        await WaitForAsync(() => cache.InspectCachedSlot(Scope.Environment).Snapshot?.Graph.Revision == 21);
        await cts.CancelAsync();
        await runTask;

        probe.MaxInFlight.Should().Be(1, "burst notifications must never overlap multiple reloads on one replica");
        probe.TotalLoads.Should().Be(2, "one initial reload plus one coalesced follow-up to catch up from rev 5 to rev 21");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coalescer_NotificationDuringInFlightOnDemandLoad_ReplacesStaleLoadWithCommittedRevision()
    {
        var cache = CreateCache();
        var initialLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var onDemandTask = cache.GetOrLoadAsync(
            Scope.Environment,
            async ct =>
            {
                initialLoadStarted.TrySetResult();
                await releaseInitialLoad.Task.WaitAsync(ct);
                return BuildSnapshot(1, "etag-1");
            }).AsTask();
        await initialLoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var coalescer = new MetadataV2RevisionRefreshCoalescer(
            cache,
            Scope,
            _ => ValueTask.FromResult(BuildSnapshot(2, "etag-2")));
        using var cts = new CancellationTokenSource();
        var runTask = coalescer.RunAsync(cts.Token);

        coalescer.EnqueueNotification(MetadataV2RevisionNotification.ForPublish(BuildSnapshot(2, "etag-2"), Scope));
        await WaitForAsync(() => cache.InspectCachedSlot(Scope.Environment).Snapshot?.Graph.Revision == 2);

        releaseInitialLoad.SetResult();
        _ = await onDemandTask;
        await cts.CancelAsync();
        await runTask;

        cache.InspectCachedSlot(Scope.Environment).Snapshot?.Graph.Revision.Should().Be(2);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coalescer_WhenReloadThrows_InvalidatesCacheAndContinuesProcessingLaterNotifications()
    {
        var cache = CreateCache();
        _ = await cache.GetOrLoadAsync(Scope.Environment, _ => ValueTask.FromResult(BuildSnapshot(1, "etag-1")));
        var probe = new FailOnceReloadProbe();
        using var coalescer = new MetadataV2RevisionRefreshCoalescer(cache, Scope, probe.LoadAsync);
        using var cts = new CancellationTokenSource();
        var runTask = coalescer.RunAsync(cts.Token);

        coalescer.EnqueueNotification(MetadataV2RevisionNotification.ForPublish(BuildSnapshot(2, "etag-2"), Scope));
        await probe.FirstAttemptFailed.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => cache.InspectCachedSlot(Scope.Environment).Status == MetadataV2CacheSlotStatus.Empty);

        _ = await cache.GetOrLoadAsync(Scope.Environment, _ => ValueTask.FromResult(BuildSnapshot(2, "etag-2")));
        coalescer.EnqueueNotification(MetadataV2RevisionNotification.ForPublish(BuildSnapshot(3, "etag-3"), Scope));
        await WaitForAsync(() => cache.InspectCachedSlot(Scope.Environment).Snapshot?.Graph.Revision == 3);

        await cts.CancelAsync();
        await runTask;
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void TryBuildListenerConnectionString_DisablesPoolingAndFallsBackOnProxyOrInvalidInput()
    {
        var built = PostgresMetadataV2RevisionListener.TryBuildListenerConnectionString(
            "Host=db.internal;Port=5432;Database=honua;Username=honua;Pooling=true",
            NullLogger.Instance);
        built.Should().NotBeNull();
        var parsed = new NpgsqlConnectionStringBuilder(built);
        parsed.Pooling.Should().BeFalse();
        parsed.Multiplexing.Should().BeFalse();
        parsed.KeepAlive.Should().Be(15);
        parsed.TcpKeepAlive.Should().BeTrue();
        parsed.ApplicationName.Should().Be(PostgresMetadataV2RevisionListenerOptions.DefaultApplicationName);

        PostgresMetadataV2RevisionListener.TryBuildListenerConnectionString(
            "Host=honua.proxy-abc123.us-east-1.rds.amazonaws.com;Database=honua;Username=honua",
            NullLogger.Instance).Should().BeNull("RDS Proxy cannot hold session LISTEN connections");
        PostgresMetadataV2RevisionListener.TryBuildListenerConnectionString("   ", NullLogger.Instance).Should().BeNull();
    }

    private sealed class FailOnceReloadProbe
    {
        private readonly TaskCompletionSource _firstAttemptFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;

        public Task FirstAttemptFailed => _firstAttemptFailed.Task;

        public ValueTask<MetadataV2GraphSnapshot> LoadAsync(CancellationToken _)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                _firstAttemptFailed.TrySetResult();
                throw new InvalidOperationException("transient load error");
            }

            return ValueTask.FromResult(BuildSnapshot(3, "etag-3"));
        }
    }

    private static MetadataV2GraphSnapshotCache CreateCache()
        => new(Options.Create(new CacheOptions
        {
            MetadataGraphCacheEnabled = true,
            MetadataGraphTtlSeconds = 3600,
        }));

    private static MetadataV2GraphSnapshot BuildSnapshot(long revision, string etag)
        => new(
            new MetadataV2Graph
            {
                Environment = Scope.Environment,
                Revision = revision,
            },
            etag,
            DateTimeOffset.UtcNow);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue();
    }

    private sealed class BurstReloadProbe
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
            try
            {
                if (Interlocked.Increment(ref _totalLoads) == 1)
                {
                    _firstLoadStarted.TrySetResult();
                    await _releaseFirstLoad.Task.WaitAsync(ct);
                    return BuildSnapshot(5, "etag-5");
                }

                return BuildSnapshot(21, "etag-21");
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
                var current = Volatile.Read(ref _maxInFlight);
                if (active <= current || Interlocked.CompareExchange(ref _maxInFlight, active, current) == current)
                {
                    return;
                }
            }
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    private static readonly string OwnReplicaId = new OpsHealthRollupOptions().ResolveReplicaId();

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_JobStoreCannotBeRead_StillReportsTheFailingHealthCheck()
    {
        var snapshot = await ReadHealthSnapshotAsync(UnreadableJobStore(), HealthChecks("postgres", HealthStatus.Unhealthy));

        Assert.Equal("Unhealthy", snapshot.OverallStatus);
        Assert.Equal("Unhealthy", Assert.Single(snapshot.Health.Entries, entry => entry.Name == "postgres").Status);
        Assert.False(snapshot.Geoprocessing.Available);
        var source = Source(snapshot, EvidencePostureVocabulary.SourceIds.GpQueue);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, source.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.SourceUnavailable, source.ReasonCodes);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_OnlyTheJobStoreFails_IsDegraded()
    {
        var unread = await ReadHealthSnapshotAsync(UnreadableJobStore(), HealthChecks("postgres", HealthStatus.Healthy));
        var notConfigured = await ReadHealthSnapshotAsync(jobStore: null, HealthChecks("postgres", HealthStatus.Healthy));

        Assert.Equal("Degraded", unread.OverallStatus);
        Assert.Equal("Healthy", notConfigured.OverallStatus);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GpQueueRead_RequestIsCancelled_IsNotReportedAsAFailedRead()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException(cancelled.Token));
        var reader = new OpsGpQueueReader(NullLogger<OpsGpQueueReader>.Instance, jobStore);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(DateTimeOffset.UtcNow, cancelled.Token));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_OneReplica_DatabaseSectionIsComplete()
    {
        var snapshot = await ReadHealthSnapshotAsync(jobStore: null, HealthChecks("postgres", HealthStatus.Healthy), RunningReplicas(OwnReplicaId));

        Assert.Equal(1, snapshot.Database.ClusterReplicaCount);
        Assert.Equal(OwnReplicaId, snapshot.Database.ReplicaId);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Complete, DatabaseSource(snapshot).Completeness);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_TwoReplicas_SaysThatTheDatabaseSectionCoversOne()
    {
        var store = RunningReplicas(OwnReplicaId, "busy-peer");
        store.ReadRecentLatencyAsync(Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([new OpsHealthLatencyRow
            {
                ReplicaId = "busy-peer",
                BucketStart = DateTimeOffset.UtcNow,
                Point = new OpsHealthLatencyPoint { Protocol = "ogc", RequestCount = 1, ErrorCount = 0, P50Ms = 1, P95Ms = 1, P99Ms = 1, MaxMs = 1 },
            }]);

        var snapshot = await ReadHealthSnapshotAsync(jobStore: null, HealthChecks("postgres", HealthStatus.Healthy), store);

        Assert.Equal(2, snapshot.Database.ClusterReplicaCount);
        AssertCoversOnlyPartOfTheCluster(snapshot);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_PeerServedNoRequests_IsStillCounted()
    {
        var snapshot = await ReadHealthSnapshotAsync(
            jobStore: null, HealthChecks("postgres", HealthStatus.Healthy), RunningReplicas(OwnReplicaId, "idle-peer", "idle-peer"));

        Assert.Equal(2, snapshot.Database.ClusterReplicaCount);
        AssertCoversOnlyPartOfTheCluster(snapshot);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_ReplicaCountIsNotKnown_DatabaseSectionIsNotComplete()
    {
        var failing = Substitute.For<IOpsHealthRollupStore>();
        failing.ReadVitalsAsync(default, default, default, default).ThrowsAsyncForAnyArgs(new TimeoutException());
        var healthy = HealthChecks("postgres", HealthStatus.Healthy);

        foreach (var store in new[] { null, failing, RunningReplicas("peer-only") })
        {
            var snapshot = await ReadHealthSnapshotAsync(jobStore: null, healthy, store);

            Assert.Null(snapshot.Database.ClusterReplicaCount);
            AssertCoversOnlyPartOfTheCluster(snapshot);
            if (store is not null)
            {
                var latencySource = Source(snapshot, EvidencePostureVocabulary.SourceIds.ServingLatency);
                Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, latencySource.Completeness);
                Assert.Contains(EvidencePostureVocabulary.ReasonCodes.IncompleteCoverage, latencySource.ReasonCodes);
                Assert.Null(latencySource.Coverage?.ExpectedReplicaCount);
            }
        }
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task HealthHistory_JobStoreCannotBeRead_StoresNoSample()
    {
        var store = await FlushAsync(await ReadHealthSnapshotAsync(UnreadableJobStore(), HealthChecks("postgres", HealthStatus.Healthy)));

        await store.DidNotReceiveWithAnyArgs().WriteSampleAsync(default!, default);
        await store.ReceivedWithAnyArgs(1).DownsampleAndPruneAsync(default, default!, default);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task HealthHistory_NoJobStoreConfigured_StoresTheSample()
    {
        var store = await FlushAsync(await ReadHealthSnapshotAsync(jobStore: null, HealthChecks("postgres", HealthStatus.Healthy)));

        await store.Received(1).WriteSampleAsync(
            Arg.Is<OpsHealthRollupSample>(sample => sample.ReplicaId == OwnReplicaId && sample.Vitals.GpQueueTotal == 0), Arg.Any<CancellationToken>());
    }

    private static async Task<IOpsHealthRollupStore> FlushAsync(OpsHealthSnapshotResponse snapshot)
    {
        var store = Substitute.For<IOpsHealthRollupStore>();
        var snapshots = Substitute.For<IOpsHealthSnapshotService>();
        snapshots.GetAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        await using var services = new ServiceCollection().AddSingleton(store).AddSingleton(snapshots).BuildServiceProvider();
        using var sampler = new OpsHealthRollupSampler(
            services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new OpsHealthRollupOptions()), TimeProvider.System,
            new OpsHealthFlushSignal(), NullLogger<OpsHealthRollupSampler>.Instance);

        await sampler.RunFlushAsync(CancellationToken.None);

        return store;
    }

    private static IExecutionJobStore UnreadableJobStore()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("The job store did not answer."));
        return jobStore;
    }

    internal static IOpsHealthRollupStore RunningReplicas(params string[] replicaIds)
    {
        var store = Substitute.For<IOpsHealthRollupStore>();
        store.ReadRecentLatencyAsync(Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        store.ReadVitalsAsync(OpsHealthRollupTier.OneMinute, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([.. replicaIds.Select(id => new OpsHealthVitalsRow
            {
                ReplicaId = id,
                BucketStart = DateTimeOffset.UtcNow,
                Point = new OpsHealthVitalsPoint
                {
                    OverallStatus = "Healthy",
                    GpQueueTotal = 0,
                    DbActiveConnections = 0,
                    CacheHitRatio = 0,
                    ErrorRate = 0,
                },
            })]);
        return store;
    }

    private static void AssertCoversOnlyPartOfTheCluster(OpsHealthSnapshotResponse snapshot)
    {
        var source = DatabaseSource(snapshot);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, source.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.IncompleteCoverage, source.ReasonCodes);
    }

    private static EvidenceSourceEnvelope DatabaseSource(OpsHealthSnapshotResponse snapshot)
        => Source(snapshot, EvidencePostureVocabulary.SourceIds.DatabaseCache);

    private static EvidenceSourceEnvelope Source(OpsHealthSnapshotResponse snapshot, string sourceId)
        => Assert.Single(snapshot.EvidencePosture!.Sources, source => source.SourceId == sourceId);

    internal static HealthCheckService HealthChecks(string name, HealthStatus status)
    {
        var checks = Substitute.For<HealthCheckService>();
        checks.CheckHealthAsync(Arg.Any<Func<HealthCheckRegistration, bool>?>(), Arg.Any<CancellationToken>())
            .Returns(new HealthReport(
                new Dictionary<string, HealthReportEntry> { [name] = new(status, null, TimeSpan.Zero, null, null) }, TimeSpan.Zero));
        return checks;
    }

    internal static Task<OpsHealthSnapshotResponse> ReadHealthSnapshotAsync(
        IExecutionJobStore? jobStore,
        HealthCheckService healthCheckService,
        IOpsHealthRollupStore? rollupStore = null)
        => RunWithMetricsCollectorAsync(collector => new OpsHealthSnapshotService(
            healthCheckService,
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new()),
            new FakeAlertDispatchHealth(),
            collector,
            Options.Create(new OpsHealthRollupOptions()),
            TimeProvider.System,
            new OpsGpQueueReader(NullLogger<OpsGpQueueReader>.Instance, jobStore),
            rollupStore: rollupStore).GetAsync());

    private static Task<OpsHealthSnapshotResponse> ReadHealthSnapshotWithRollupAsync(
        IOpsHealthRollupStore rollupStore,
        OpsHealthRollupOptions rollupOptions,
        TimeProvider timeProvider)
        => RunWithMetricsCollectorAsync(collector => new OpsHealthSnapshotService(
            HealthChecks("postgres", HealthStatus.Healthy),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new()),
            new FakeAlertDispatchHealth(),
            collector,
            Options.Create(rollupOptions),
            timeProvider,
            new OpsGpQueueReader(NullLogger<OpsGpQueueReader>.Instance, jobStore: null),
            rollupStore: rollupStore).GetAsync());

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_FlushIntervalLongerThanLiveMergeWindow_StillMergesPeerLatency()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var peerBucket = now.AddSeconds(-200);
        var store = RunningReplicasAt(now, OwnReplicaId, "slow-flush-peer");
        store.ReadRecentLatencyAsync(Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<DateTimeOffset>(0) <= peerBucket
                ? [new OpsHealthLatencyRow
                {
                    ReplicaId = "slow-flush-peer",
                    BucketStart = peerBucket,
                    Point = new OpsHealthLatencyPoint { Protocol = "ogc", RequestCount = 4, ErrorCount = 0, P50Ms = 10, P95Ms = 20, P99Ms = 30, MaxMs = 40 },
                }]
                : []);
        var options = new OpsHealthRollupOptions { FlushIntervalSeconds = 300, LiveMergeRecencyWindowSeconds = 120 };

        var snapshot = await ReadHealthSnapshotWithRollupAsync(store, options, new FixedHealthClock(now));

        Assert.Equal(2, snapshot.ServingLatency.ClusterReplicaCount);
        var latencySource = Source(snapshot, EvidencePostureVocabulary.SourceIds.ServingLatency);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Complete, latencySource.Completeness);
        Assert.Equal(2, latencySource.Coverage?.ObservedReplicaCount);
        Assert.Equal(2, latencySource.Coverage?.ExpectedReplicaCount);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_PeerInVitalsMissingFromLatencyMerge_ReportsIncompleteCoverage()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var store = RunningReplicasAt(now, OwnReplicaId, "silent-peer");
        var options = new OpsHealthRollupOptions { FlushIntervalSeconds = 300, LiveMergeRecencyWindowSeconds = 120 };

        var snapshot = await ReadHealthSnapshotWithRollupAsync(store, options, new FixedHealthClock(now));

        Assert.Equal(1, snapshot.ServingLatency.ClusterReplicaCount);
        var latencySource = Source(snapshot, EvidencePostureVocabulary.SourceIds.ServingLatency);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, latencySource.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.IncompleteCoverage, latencySource.ReasonCodes);
        Assert.Equal(1, latencySource.Coverage?.ObservedReplicaCount);
        Assert.Equal(2, latencySource.Coverage?.ExpectedReplicaCount);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_StoppedPeerInLatencyWindow_DoesNotMaskMissingLivePeer()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var store = RunningReplicasAt(now, OwnReplicaId, "live-peer");
        store.ReadRecentLatencyAsync(Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([new OpsHealthLatencyRow
            {
                ReplicaId = "stopped-peer",
                BucketStart = now.AddSeconds(-400),
                Point = new OpsHealthLatencyPoint { Protocol = "ogc", RequestCount = 3, ErrorCount = 0, P50Ms = 5, P95Ms = 10, P99Ms = 15, MaxMs = 20 },
            }]);
        var options = new OpsHealthRollupOptions { FlushIntervalSeconds = 45, LiveMergeRecencyWindowSeconds = 600 };

        var snapshot = await ReadHealthSnapshotWithRollupAsync(store, options, new FixedHealthClock(now));

        var latencySource = Source(snapshot, EvidencePostureVocabulary.SourceIds.ServingLatency);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, latencySource.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.IncompleteCoverage, latencySource.ReasonCodes);
        Assert.Equal(2, latencySource.Coverage?.ObservedReplicaCount);
        Assert.Equal(2, latencySource.Coverage?.ExpectedReplicaCount);
    }

    private static IOpsHealthRollupStore RunningReplicasAt(DateTimeOffset at, params string[] replicaIds)
    {
        var store = Substitute.For<IOpsHealthRollupStore>();
        store.ReadRecentLatencyAsync(Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        store.ReadVitalsAsync(OpsHealthRollupTier.OneMinute, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([.. replicaIds.Select(id => new OpsHealthVitalsRow
            {
                ReplicaId = id,
                BucketStart = at,
                Point = new OpsHealthVitalsPoint
                {
                    OverallStatus = "Healthy",
                    GpQueueTotal = 0,
                    DbActiveConnections = 0,
                    CacheHitRatio = 0,
                    ErrorRate = 0,
                },
            })]);
        return store;
    }

    private sealed class FixedHealthClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

[Collection("HonuaTelemetry")]
[Protocol(TestProtocols.TestQuality)]
public sealed class OpsHealthSnapshotLatencyMergeTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetAsync_SkewedLocalAndPeerLatencySketches_MergesDistributionInsteadOfWeightedAverage()
    {
        const string Protocol = "ogc-sketch-merge";
        var localDurations = Enumerable.Repeat(10d, 100).ToArray();
        var peerDurations = Enumerable.Repeat(5000d, 10).ToArray();
        var peerDistribution = LatencyDistribution.FromDurations(peerDurations);
        var expectedMerged = LatencyDistribution.FromDurations(localDurations).Merge(peerDistribution);
        var store = CreatePeerLatencyStore(Protocol, peerDurations.Length, peerDistribution);

        HonuaTelemetry.ConfigureServingLatency(TimeSpan.FromMinutes(5), 4096);
        try
        {
            foreach (var duration in localDurations)
            {
                HonuaTelemetry.RecordServingLatencySample(Protocol, statusCode: 200, durationMs: duration);
            }

            var snapshot = await OpsFindingsServiceTests.ReadHealthSnapshotAsync(
                jobStore: null,
                OpsFindingsServiceTests.HealthChecks("postgres", HealthStatus.Healthy),
                store);

            var merged = Assert.Single(snapshot.ServingLatency.Protocols, item => item.Protocol == Protocol);
            Assert.Equal(localDurations.Length + peerDurations.Length, merged.RequestCount);
            Assert.Equal(expectedMerged.Quantile(0.50), merged.P50Ms);
            Assert.Equal(expectedMerged.Quantile(0.95), merged.P95Ms);
            Assert.Equal(expectedMerged.Quantile(0.99), merged.P99Ms);
            Assert.Equal(5000, merged.MaxMs);
        }
        finally
        {
            HonuaTelemetry.ConfigureServingLatency(TimeSpan.FromMinutes(5), 4096);
        }
    }

    private static IOpsHealthRollupStore CreatePeerLatencyStore(
        string protocol,
        int requestCount,
        LatencyDistribution distribution)
    {
        var store = OpsFindingsServiceTests.RunningReplicas(new OpsHealthRollupOptions().ResolveReplicaId(), "slow-peer");
        store.ReadRecentLatencyAsync(Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([new OpsHealthLatencyRow
            {
                ReplicaId = "slow-peer",
                BucketStart = DateTimeOffset.UtcNow,
                Point = new OpsHealthLatencyPoint
                {
                    Protocol = protocol,
                    RequestCount = requestCount,
                    ErrorCount = 0,
                    P50Ms = 5000,
                    P95Ms = 5000,
                    P99Ms = 5000,
                    MaxMs = 5000,
                    Distribution = distribution,
                },
            }]);
        return store;
    }
}

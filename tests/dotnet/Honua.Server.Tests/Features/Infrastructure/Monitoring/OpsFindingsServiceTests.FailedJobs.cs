// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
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

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedJobsIncludingFileImports_BecomeOneFindingPerWorkload()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        var import = BuildJob("import", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport, WorkloadName = "file-import:parcels" },
            ErrorMessage = "Invalid geometry",
        };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Statuses.SequenceEqual(new[] { ExecutionJobStatus.Failed })),
                Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items =
                [
                    BuildJob("first", ExecutionJobStatus.Failed, "aws-batch") with { ErrorMessage = "Out of disk" },
                    BuildJob("second", ExecutionJobStatus.Failed, "aws-batch"),
                    BuildJob("stale", ExecutionJobStatus.Failed, "aws-batch") with { UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2) },
                    import,
                ],
            });
        var service = CreateService(jobStore: jobStore);

        var findings = await service.EvaluateAsync();

        var jobFindings = findings.Where(f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed).ToArray();
        Assert.Equal(2, jobFindings.Length);

        var systemFinding = Assert.Single(jobFindings, f => f.Subject.WorkloadId == "test-workload");
        Assert.Equal(OpsFindingSeverity.Warning, systemFinding.Severity);
        Assert.Contains("2 runs", systemFinding.Explanation, StringComparison.Ordinal);
        Assert.Equal(2, systemFinding.EvidenceRefs.Count);

        var importFinding = Assert.Single(jobFindings, f => f.Subject.WorkloadId == "file-import:parcels");
        Assert.Equal(OpsFindingSeverity.Warning, importFinding.Severity);
        Assert.Contains("Invalid geometry", importFinding.Explanation, StringComparison.Ordinal);
        Assert.Single(importFinding.EvidenceRefs);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedJobsAcrossPages_ReportsAllWorkloads()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        var import = BuildJob("import", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport, WorkloadName = "file-import:roads" },
        };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Cursor == null), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [import], NextCursor = "next" });
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Cursor == "next"), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [BuildJob("system", ExecutionJobStatus.Failed, "aws-batch")] });

        var findings = await CreateService(jobStore: jobStore).EvaluateAsync();

        var jobFindings = findings.Where(f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed).ToArray();
        Assert.Equal(2, jobFindings.Length);
        Assert.Contains(jobFindings, f => f.Subject.WorkloadId == "file-import:roads");
        Assert.Contains(jobFindings, f => f.Subject.WorkloadId == "test-workload");
    }

    [UnitTheory]
    [InlineData("next", EvidencePostureVocabulary.Completeness.Partial)]
    [InlineData(null, EvidencePostureVocabulary.Completeness.Complete)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedJobPages_PublishPartialEvidenceOnlyWhenPagesRemainUnread(string? nextCursor, string expected)
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items = [BuildJob("failed", ExecutionJobStatus.Failed, "aws-batch")],
                NextCursor = nextCursor,
            });

        var evaluation = await CreateService(jobStore: jobStore).EvaluateWithEvidenceAsync();

        var source = Assert.Single(evaluation.Posture.Sources,
            item => OpsFindingEvidenceMap.RequiredSourceIds(OpsFindingsService.RuleBackgroundJobFailed).Contains(item.SourceId));
        Assert.Equal(expected, source.Completeness);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedJobPagesRemainUnread_KeepsTheQueueDepthFindingActionable()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([BuildJob("queued", ExecutionJobStatus.Queued, "aws-batch")]);
        jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items = [BuildJob("failed", ExecutionJobStatus.Failed, "aws-batch")],
                NextCursor = "next",
            });
        var service = CreateService(jobStore: jobStore, options: new OpsFindingsOptions { GpQueueDepthThreshold = 1 });

        var evaluation = await service.EvaluateWithEvidenceAsync();

        var queueDepth = Assert.Single(evaluation.Findings, finding => finding.Rule == OpsFindingsService.RuleGpQueueDepth);
        var failedJob = Assert.Single(evaluation.Findings, finding => finding.Rule == OpsFindingsService.RuleBackgroundJobFailed);
        Assert.True(OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, queueDepth, out _));
        Assert.False(OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, failedJob, out _));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_WithFailedFileImportInLast24h_ReportsFailedCountsAndDegradesOverallStatus()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(kind: null, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Array.Empty<ExecutionJobRecord>());
        var failedImport = BuildJob("import-fail", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import-fail", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport, WorkloadName = "file-import:parcels" },
        };
        var staleFailure = BuildJob("stale-fail", ExecutionJobStatus.Failed, "local") with
        {
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2),
        };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Statuses.SequenceEqual(new[] { ExecutionJobStatus.Failed })),
                Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [failedImport, staleFailure] });

        var healthCheckService = Substitute.For<HealthCheckService>();
        healthCheckService.CheckHealthAsync(Arg.Any<Func<HealthCheckRegistration, bool>?>(), Arg.Any<CancellationToken>())
            .Returns(new HealthReport(new Dictionary<string, HealthReportEntry>(), HealthStatus.Healthy, TimeSpan.FromMilliseconds(5)));

        var snapshot = await ReadHealthSnapshotAsync(jobStore, healthCheckService);

        Assert.Equal(1, snapshot.Geoprocessing.FailedLast24h);
        Assert.Equal(1, snapshot.Geoprocessing.FailedByKindLast24h[nameof(ExecutionJobKind.FileImport)]);
        Assert.Equal("Degraded", snapshot.OverallStatus);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_JobStoreCannotBeRead_StillReportsTheFailingHealthCheck()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<ExecutionJobRecord>>>(_ => throw new TimeoutException("Connection to 10.0.0.5 timed out."));

        var snapshot = await ReadHealthSnapshotAsync(jobStore, HealthChecks("postgres", HealthStatus.Unhealthy));

        Assert.Equal("Unhealthy", snapshot.OverallStatus);
        Assert.Equal("Unhealthy", Assert.Single(snapshot.Health.Entries, entry => entry.Name == "postgres").Status);
        Assert.False(snapshot.Geoprocessing.Available);
        var source = Assert.Single(snapshot.EvidencePosture!.Sources, item => item.SourceId == EvidencePostureVocabulary.SourceIds.GpQueue);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, source.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.SourceUnavailable, source.ReasonCodes);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsHealthSnapshot_TwoReplicas_SaysThatTheDatabaseSectionCoversOne()
    {
        var peers = Substitute.For<IOpsHealthRollupStore>();
        peers.ReadRecentLatencyAsync(Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([new OpsHealthLatencyRow
            {
                ReplicaId = "peer",
                BucketStart = DateTimeOffset.UtcNow,
                Point = new OpsHealthLatencyPoint { Protocol = "ogc", RequestCount = 1, ErrorCount = 0, P50Ms = 1, P95Ms = 1, P99Ms = 1, MaxMs = 1 },
            }]);

        var alone = await ReadHealthSnapshotAsync(jobStore: null, HealthChecks("postgres", HealthStatus.Healthy));
        var clustered = await ReadHealthSnapshotAsync(jobStore: null, HealthChecks("postgres", HealthStatus.Healthy), peers);

        Assert.Equal(1, alone.Database.ClusterReplicaCount);
        Assert.Equal(2, clustered.Database.ClusterReplicaCount);
        Assert.Equal(new OpsHealthRollupOptions().ResolveReplicaId(), clustered.Database.ReplicaId);
        var source = Assert.Single(clustered.EvidencePosture!.Sources, item => item.SourceId == EvidencePostureVocabulary.SourceIds.DatabaseCache);
        Assert.NotEqual(EvidencePostureVocabulary.Completeness.Complete, source.Completeness);
    }

    private static HealthCheckService HealthChecks(string name, HealthStatus status)
    {
        var checks = Substitute.For<HealthCheckService>();
        checks.CheckHealthAsync(Arg.Any<Func<HealthCheckRegistration, bool>?>(), Arg.Any<CancellationToken>())
            .Returns(new HealthReport(
                new Dictionary<string, HealthReportEntry> { [name] = new(status, null, TimeSpan.Zero, null, null) }, TimeSpan.Zero));
        return checks;
    }

    private static Task<OpsHealthSnapshotResponse> ReadHealthSnapshotAsync(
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

    private static async Task<T> RunWithMetricsCollectorAsync<T>(Func<ProductionMetricsCollector, Task<T>> action)
    {
        var tracker = Substitute.For<IActiveDbConnectionTracker>();
        using var pool = new ConnectionPoolMetrics(tracker);
        var cache = Substitute.For<ICacheMetricsSnapshotProvider>();
        cache.GetCacheMetricsSnapshot().Returns(new CacheMetricsSnapshot());
        var requests = Substitute.For<IHttpRequestMetricsSnapshotProvider>();
        requests.GetHttpRequestMetricsSnapshot().Returns(new HttpRequestMetricsSnapshot());
        using var services = new ServiceCollection().AddOptions<OpsFindingsOptions>().Services.BuildServiceProvider();
        using var collector = new ProductionMetricsCollector(pool, tracker, cache, requests,
            NullLogger<ProductionMetricsCollector>.Instance, services);
        return await action(collector);
    }
}

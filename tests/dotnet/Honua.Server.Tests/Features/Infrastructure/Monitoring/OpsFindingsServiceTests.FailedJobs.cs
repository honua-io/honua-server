// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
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
            ErrorMessage = "Row 4: Column 'name' holds 'row-value'.",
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
        var service = CreateServiceForFailedImport(jobStore, import);

        var findings = await service.EvaluateAsync();

        var jobFindings = findings.Where(f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed).ToArray();
        Assert.Equal(2, jobFindings.Length);

        var systemFinding = Assert.Single(jobFindings, f => f.Subject.WorkloadId == "test-workload");
        Assert.Equal(OpsFindingSeverity.Warning, systemFinding.Severity);
        Assert.Contains("2 runs", systemFinding.Explanation, StringComparison.Ordinal);
        Assert.Equal(2, systemFinding.EvidenceRefs.Count);

        var importFinding = Assert.Single(jobFindings, f => f.Subject.WorkloadId == "file-import:parcels");
        Assert.Equal(OpsFindingSeverity.Warning, importFinding.Severity);
        Assert.Contains($"Import failed ({ImportValidationErrorCodes.SourceFileInvalid}).", importFinding.Explanation, StringComparison.Ordinal);
        Assert.Contains($"import job '{import.OperationId}'", importFinding.Explanation, StringComparison.Ordinal);
        Assert.DoesNotContain("row-value", importFinding.Explanation, StringComparison.Ordinal);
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

    private static async Task<T> RunWithMetricsCollectorAsync<T>(Func<ProductionMetricsCollector, Task<T>> action)
    {
        var tracker = Substitute.For<IActiveDbConnectionTracker>();
        using var pool = new ConnectionPoolMetrics(tracker);
        pool.UpdatePoolSize(100);
        var cache = Substitute.For<ICacheMetricsSnapshotProvider>();
        cache.GetCacheMetricsSnapshot().Returns(new CacheMetricsSnapshot());
        var requests = Substitute.For<IHttpRequestMetricsSnapshotProvider>();
        requests.GetHttpRequestMetricsSnapshot().Returns(new HttpRequestMetricsSnapshot());
        using var services = new ServiceCollection().AddOptions<OpsFindingsOptions>().Services.BuildServiceProvider();
        using var collector = new ProductionMetricsCollector(pool, tracker, cache, requests,
            NullLogger<ProductionMetricsCollector>.Instance, services);
        return await action(collector);
    }

    private static OpsFindingsService CreateServiceForFailedImport(IExecutionJobStore jobStore, ExecutionJobRecord import)
    {
        var jobProgress = Substitute.For<IUniversalProgressStore>();
        jobProgress.GetProgressAsync<ImportProgress>(import.OperationId, Arg.Any<CancellationToken>())
            .Returns(new ImportProgress
            {
                JobId = import.OperationId,
                Status = ImportStatus.Failed,
                TableName = "parcels",
                Format = SupportedFileFormat.Csv,
                StartedAt = import.CreatedAt,
                ErrorCode = ImportValidationErrorCodes.SourceFileInvalid,
                ErrorMessage = import.ErrorMessage,
            });
        return new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            gateway: Substitute.For<IOperationGateway>(),
            jobStore: jobStore,
            extendedSignals: new OpsFindingsExtendedSignals { JobProgress = jobProgress });
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_NonImportFailedJob_RedactsCredentialsFromExplanation()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Statuses.SequenceEqual(new[] { ExecutionJobStatus.Failed })),
                Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items =
                [
                    BuildJob("gp-fail", ExecutionJobStatus.Failed, "aws-batch") with
                    {
                        ErrorMessage = "Failed connecting with Password=super-secret-value to https://example.test/data?token=abc123"
                    }
                ],
            });

        var findings = await CreateService(jobStore: jobStore).EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed);
        Assert.DoesNotContain("super-secret-value", finding.Explanation, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ThrowingImportProgressRead_StillReportsOtherFailedWorkloadsAndLogsWarning()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        var import = BuildJob("import-err", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import-err", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport, WorkloadName = "file-import:parcels" },
        };
        var system = BuildJob("gp-err", ExecutionJobStatus.Failed, "aws-batch") with { ErrorMessage = "Out of disk" };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(q => q.Statuses.SequenceEqual(new[] { ExecutionJobStatus.Failed })), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [import, system] });
        var jobProgress = Substitute.For<IUniversalProgressStore>();
        jobProgress.GetProgressAsync<ImportProgress>(import.OperationId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ImportProgress?>(new InvalidOperationException("secret-progress-detail")));
        var logger = Substitute.For<ILogger<OpsFindingsCollectionLedger>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            jobStore: jobStore,
            extendedSignals: new OpsFindingsExtendedSignals { JobProgress = jobProgress, CollectionLedger = new OpsFindingsCollectionLedger(logger) });

        var evaluation = await service.EvaluateWithEvidenceAsync();
        await service.EvaluateWithEvidenceAsync();

        var jobFindings = evaluation.Findings.Where(f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed).ToArray();
        Assert.Equal(2, jobFindings.Length);
        var importFinding = Assert.Single(jobFindings, f => f.Subject.WorkloadId == "file-import:parcels");
        Assert.Contains("import job 'import-err'", importFinding.Explanation, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-progress-detail", importFinding.Explanation, StringComparison.Ordinal);
        Assert.Contains(jobFindings, f => f.Subject.WorkloadId == "test-workload");
        var message = Assert.Single(logger.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(ILogger.Log)).GetArguments()[2]?.ToString() ?? string.Empty;
        Assert.Contains(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, message, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidOperationException), message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-progress-detail", message, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_MultipleFailingImportProgressReadsWithDifferentExceptions_PreservesRateLimit()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        var firstImport = BuildJob("import-a", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import-a", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport, WorkloadName = "file-import:alpha" },
        };
        var secondImport = BuildJob("import-b", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import-b", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport, WorkloadName = "file-import:beta" },
        };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(q => q.Statuses.SequenceEqual(new[] { ExecutionJobStatus.Failed })), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [firstImport, secondImport] });
        var jobProgress = Substitute.For<IUniversalProgressStore>();
        jobProgress.GetProgressAsync<ImportProgress>(firstImport.OperationId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ImportProgress?>(new InvalidOperationException("secret-a")));
        jobProgress.GetProgressAsync<ImportProgress>(secondImport.OperationId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ImportProgress?>(new TimeoutException("secret-b")));
        var logger = Substitute.For<ILogger<OpsFindingsCollectionLedger>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            jobStore: jobStore,
            extendedSignals: new OpsFindingsExtendedSignals { JobProgress = jobProgress, CollectionLedger = new OpsFindingsCollectionLedger(logger) });

        await service.EvaluateWithEvidenceAsync();
        await service.EvaluateWithEvidenceAsync();

        var call = Assert.Single(logger.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(ILogger.Log));
        var message = call.GetArguments()[2]?.ToString() ?? string.Empty;
        Assert.Contains(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, message, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidOperationException), message, StringComparison.Ordinal);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailingJobStore_MarksQueueSourceUnavailableAndKeepsOtherFindings()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<ExecutionJobRecord>>(new InvalidOperationException("db down")));
        var driftProbe = Substitute.For<ILayerSourceDriftProbe>();
        driftProbe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult([new LayerSourceDriftEntry(7, "roads") { SourceMissing = true }]));

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            jobStore: jobStore,
            extendedSignals: new OpsFindingsExtendedSignals { LayerSourceDriftProbe = driftProbe });

        var evaluation = await service.EvaluateWithEvidenceAsync();

        Assert.Contains(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
        var queueSource = Assert.Single(
            evaluation.Posture.Sources,
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsGpQueue);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, queueSource.Completeness);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_HangingRead_TimesOutAndMarksOnlyThatSourceUnavailable()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return (IReadOnlyList<ExecutionJobRecord>)[];
            });
        var driftProbe = Substitute.For<ILayerSourceDriftProbe>();
        driftProbe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult([new LayerSourceDriftEntry(9, "parcels") { SourceMissing = true }]));

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions { SourceReadTimeoutSeconds = 1 }),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            jobStore: jobStore,
            extendedSignals: new OpsFindingsExtendedSignals { LayerSourceDriftProbe = driftProbe });

        var evaluation = await service.EvaluateWithEvidenceAsync();

        Assert.Contains(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
        var queueSource = Assert.Single(
            evaluation.Posture.Sources,
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsGpQueue);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, queueSource.Completeness);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_QueuedJobPastStartThreshold_RaisesStalledQueuedJobFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var stalledJob = new ExecutionJobRecord
        {
            OperationId = "op-stalled-1",
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-30),
            Status = ExecutionJobStatus.Queued,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadId = "buffer",
                WorkloadName = "buffer-tool",
                Backend = "local",
                TargetKind = BatchComputeTargetKind.LocalProcess,
            },
            Audit = new OperationAuditInfo { RequestedBy = "user", CorrelationId = "corr-1" },
        };
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ExecutionJobRecord>>([stalledJob]));

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions { QueuedJobStartThresholdMinutes = 15 }),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            jobStore: jobStore);

        var evaluation = await service.EvaluateWithEvidenceAsync();

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleQueuedJobStalled);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Contains("execution-job:op-stalled-1", finding.EvidenceRefs, StringComparer.Ordinal);
        Assert.Equal([EvidencePostureVocabulary.SourceIds.FindingsGpQueue], OpsFindingEvidenceMap.RequiredSourceIds(finding));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_CachedDriftResult_ReportsOriginalObservedAt()
    {
        var cachedAt = DateTimeOffset.UtcNow.AddMinutes(-20);
        var probe = Substitute.For<ILayerSourceDriftProbe>();
        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult([]) { OldestObservedAt = cachedAt });

        var evaluation = await CreateDriftService(probe).EvaluateWithEvidenceAsync();

        var source = Assert.Single(
            evaluation.Posture.Sources,
            item => item.SourceId == OpsFindingsService.LayerSourceDriftSourceId);
        Assert.Equal(cachedAt, source.ObservedAt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_IsolatedReadFailures_EmitRateLimitedWarningsNamingSourceAndFailureClass()
    {
        var logger = Substitute.For<ILogger<OpsFindingsCollectionLedger>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<ExecutionJobRecord>>(new InvalidOperationException("secret-queue")));
        var driftProbe = Substitute.For<ILayerSourceDriftProbe>();
        driftProbe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<LayerSourceDriftScanResult>(new InvalidOperationException("secret-drift")));
        var rollupStore = Substitute.For<IOpsHealthRollupStore>();
        rollupStore.ReadLatencyAsync(Arg.Any<OpsHealthRollupTier>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<OpsHealthLatencyRow>>(new InvalidOperationException("secret-rollup")));
        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            jobStore: jobStore,
            extendedSignals: new OpsFindingsExtendedSignals
            {
                LayerSourceDriftProbe = driftProbe,
                RollupStore = rollupStore,
                CollectionLedger = new OpsFindingsCollectionLedger(logger),
            });

        await service.EvaluateWithEvidenceAsync();
        await service.EvaluateWithEvidenceAsync();

        var messages = logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(c => c.GetArguments()[2]?.ToString() ?? string.Empty).ToArray();
        Assert.Equal(3, messages.Length);
        Assert.Contains(messages, m => m.Contains(EvidencePostureVocabulary.SourceIds.FindingsGpQueue, StringComparison.Ordinal) && m.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains(OpsFindingsService.LayerSourceDriftSourceId, StringComparison.Ordinal) && m.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains(EvidencePostureVocabulary.SourceIds.FindingsServingLatencyRollup, StringComparison.Ordinal) && m.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains("secret-", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_IsolatedReadTimeout_EmitsRateLimitedWarningNamingSourceAndTimeoutClass()
    {
        var logger = Substitute.For<ILogger<OpsFindingsCollectionLedger>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return (IReadOnlyList<ExecutionJobRecord>)[];
            });

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions { SourceReadTimeoutSeconds = 1 }),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            jobStore: jobStore,
            extendedSignals: new OpsFindingsExtendedSignals
            {
                CollectionLedger = new OpsFindingsCollectionLedger(logger),
            });

        await service.EvaluateWithEvidenceAsync();
        await service.EvaluateWithEvidenceAsync();

        var call = Assert.Single(logger.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(ILogger.Log));
        var message = call.GetArguments()[2]?.ToString() ?? string.Empty;
        Assert.Contains(EvidencePostureVocabulary.SourceIds.FindingsGpQueue, message, StringComparison.Ordinal);
        Assert.Contains(nameof(TimeoutException), message, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ExternalEventsStoreFailure_PreservesFiveMinuteWarningRateLimit()
    {
        var logger = Substitute.For<ILogger<OpsFindingsCollectionLedger>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var externalEventStore = Substitute.For<IOpsExternalEventStore>();
        externalEventStore.ReadRecentAsync(Arg.Any<OpsExternalEventQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<OpsExternalEvent>>(new InvalidOperationException("secret-external-error")));

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            extendedSignals: new OpsFindingsExtendedSignals
            {
                ExternalEventStore = externalEventStore,
                CollectionLedger = new OpsFindingsCollectionLedger(logger),
            });

        await service.EvaluateWithEvidenceAsync();
        await service.EvaluateWithEvidenceAsync();

        var call = Assert.Single(logger.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(ILogger.Log));
        var message = call.GetArguments()[2]?.ToString() ?? string.Empty;
        Assert.Contains(EvidencePostureVocabulary.SourceIds.FindingsExternalEvents, message, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidOperationException), message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-external-error", message, StringComparison.Ordinal);
    }
}

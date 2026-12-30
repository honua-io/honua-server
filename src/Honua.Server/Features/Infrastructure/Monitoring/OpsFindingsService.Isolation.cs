// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    private async Task<OpsFindingsEvaluation> EvaluateWithEvidenceIsolatedAsync(CancellationToken cancellationToken)
    {
        var pass = new EvaluationPass
        {
            Now = _clock.GetUtcNow(),
            Options = _options.CurrentValue,
            Timeout = TimeSpan.FromSeconds(_options.CurrentValue.SourceReadTimeoutSeconds),
            Findings = [],
            WorkflowCollection = CreateWorkflowCollection(),
        };

        var managedRead = await ReadManagedTargetsAsync(pass, cancellationToken).ConfigureAwait(false);
        var alertSource = EvaluateSynchronousRules(pass);
        var coreStatus = await EvaluateCoreStoreRulesAsync(pass, cancellationToken).ConfigureAwait(false);
        var extraStatus = await EvaluateExtendedRulesAsync(pass, cancellationToken).ConfigureAwait(false);
        var storeSources = CollectStoreSources(coreStatus, extraStatus);
        if (!managedRead.Succeeded)
        {
            storeSources.Add(UnavailableSource(ManagedComposeObserver.SourceId, ManagedComposeObserver.SourceId));
        }
        var posture = BuildEvidencePosture(pass.Now, pass.Options, new PostureReadStatus
        {
            RollupDegraded = coreStatus.RollupDegraded,
            PreflightFailed = coreStatus.PreflightFailed,
            GpQueueFailed = coreStatus.GpQueueFailed,
            AlertSource = alertSource,
            StoreSources = storeSources,
            ManagedTargets = managedRead.Value ?? [],
        });
        return CreateEvaluation(pass.Now, pass.Findings, posture) with { UncheckedFindingIds = extraStatus.UncheckedFindingIds };
    }

    private OpsFindingsStoreCollection? CreateWorkflowCollection()
        => _workflowStore is null
            ? null
            : new OpsFindingsStoreCollection(
                EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                WorkflowOperationStoreBackendId,
                _clock);

    private async Task<SourceReadOutcome<IReadOnlyList<OpsManagedTargetHealthView>>> ReadManagedTargetsAsync(
        EvaluationPass pass,
        CancellationToken cancellationToken)
    {
        var managedRead = _managedComposeObserver is null
            ? new SourceReadOutcome<IReadOnlyList<OpsManagedTargetHealthView>> { Succeeded = true, Value = [] }
            : await ReadWithIsolationAsync(
                new IsolatedSourceRead(ManagedComposeObserver.SourceId, "managed-compose", pass.Timeout),
                _managedComposeObserver.ReadAsync,
                cancellationToken).ConfigureAwait(false);
        pass.ManagedTargets = managedRead.Value ?? [];
        EvaluateManagedComposeServices(pass.Now, pass.ManagedTargets, pass.Findings);
        return managedRead;
    }

    private EvidenceSourceEnvelope EvaluateSynchronousRules(EvaluationPass pass)
    {
        var alertObservation = _alertHealth.LastObservation;
        EvaluateAlertDispatchBacklog(pass.Now, pass.Options, pass.Findings, alertObservation?.Backlog);
        EvaluateAlertDispatchChannelFailures(pass.Now, pass.Options, pass.Findings, alertObservation?.Backlog);
        EvaluateLocalBackendSubstrate(pass.Now, pass.Findings);
        EvaluatePlatformReleaseSkew(pass.Now, pass.Findings);
        EvaluateDbBoundedAdmissionPressure(pass.Now, pass.Options, pass.Findings);
        EvaluateAnonymousAdmissionPressure(pass.Now, pass.Findings);
        return BuildAlertDispatchSource(alertObservation);
    }

    private async Task<CoreRuleResults> EvaluateCoreStoreRulesAsync(
        EvaluationPass pass,
        CancellationToken cancellationToken)
    {
        var preflight = await ReadWithIsolationAsync(
            IsolatedSourceRead.Managed(EvidencePostureVocabulary.SourceIds.FindingsDeployPreflight, "deploy-preflight", pass.Timeout),
            token => EvaluatePendingContractMigrationsAsync(pass.Now, pass.Findings, token), cancellationToken).ConfigureAwait(false);
        var gpQueue = await RunWithIsolationAsync(
            new(EvidencePostureVocabulary.SourceIds.FindingsGpQueue, "gp-queue", pass.Timeout),
            token => EvaluateGpQueueDepthAsync(pass.Now, pass.Options, pass.Findings, token), cancellationToken).ConfigureAwait(false);
        var failedJobs = await ReadWithIsolationAsync(
            IsolatedSourceRead.Managed(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, "failed-jobs", pass.Timeout),
            token => EvaluateFailedJobsAsync(pass.Now, pass.Findings, token), cancellationToken).ConfigureAwait(false);
        var workflowTarget = IsolatedSourceRead.Managed(
            EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations, "workflow-operations", pass.Timeout);
        var deployManual = await RunWithIsolationAsync(
            workflowTarget, token => EvaluateDeployManualInterventionAsync(pass.Now, pass.Findings, pass.WorkflowCollection, token),
            cancellationToken).ConfigureAwait(false);
        var rollup = await ReadWithIsolationAsync(
            IsolatedSourceRead.Managed(EvidencePostureVocabulary.SourceIds.FindingsServingLatencyRollup, "serving-latency-rollup", pass.Timeout),
            token => EvaluateServingLatencySloAsync(pass.Now, pass.Options, pass.Findings, token), cancellationToken).ConfigureAwait(false);
        var releaseDivergence = await RunWithIsolationAsync(
            workflowTarget,
            token => EvaluatePlatformReleaseRuntimeDivergenceAsync(pass.Now, pass.Findings, pass.WorkflowCollection, pass.ManagedTargets, token),
            cancellationToken).ConfigureAwait(false);

        return new CoreRuleResults
        {
            PreflightFailed = !preflight.Succeeded || !preflight.Value,
            GpQueueFailed = !gpQueue.Succeeded,
            RollupDegraded = !rollup.Succeeded || rollup.Value,
            FailedJobSource = failedJobs.Succeeded && failedJobs.Value is not null
                ? failedJobs.Value
                : UnavailableSource(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, JobStoreBackendId),
            WorkflowSource = ResolveWorkflowSource(pass.WorkflowCollection, deployManual, releaseDivergence),
        };
    }

    private EvidenceSourceEnvelope ResolveWorkflowSource(
        OpsFindingsStoreCollection? workflowCollection,
        SourceReadOutcome<bool> deployManual,
        SourceReadOutcome<bool> releaseDivergence)
        => !deployManual.Succeeded || !releaseDivergence.Succeeded
            ? UnavailableSource(EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations, WorkflowOperationStoreBackendId)
            : workflowCollection?.Publish(_collectionLedger, SignalValidity)
                ?? EvidencePostureFactory.NotConfigured(
                    EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations,
                    EvidencePostureVocabulary.BackendKinds.DurableStore,
                    WorkflowOperationStoreBackendId);

    private async Task<ExtendedRuleResults> EvaluateExtendedRulesAsync(
        EvaluationPass pass,
        CancellationToken cancellationToken)
    {
        var selfChecks = await EvaluateSelfChecksIsolatedAsync(pass.Now, pass.Timeout, cancellationToken).ConfigureAwait(false);
        if (selfChecks is not null)
        {
            pass.Findings.AddRange(selfChecks.Findings);
        }

        var cache = await ReadWithIsolationAsync(
            new(EvidencePostureVocabulary.SourceIds.FindingsCacheObservability, "cache-observability", pass.Timeout),
            token => EvaluateCacheSignalsAsync(new CacheEvaluationContext(pass.Now, pass.Options, pass.Findings), token), cancellationToken).ConfigureAwait(false);
        var catalog = await ReadWithIsolationAsync(
            new(EvidencePostureVocabulary.SourceIds.FindingsCatalogRollbacks, "catalog-rollbacks", pass.Timeout),
            token => EvaluateCatalogRollbacksAsync(pass.Findings, token), cancellationToken).ConfigureAwait(false);
        var drift = await ReadWithIsolationAsync(
            IsolatedSourceRead.Managed(LayerSourceDriftSourceId, "layer-source-drift-scan", pass.Timeout),
            token => EvaluateLayerSourceDriftAsync(pass.Now, pass.Findings, token), cancellationToken).ConfigureAwait(false);
        var external = await ReadWithIsolationAsync(
            IsolatedSourceRead.Managed(EvidencePostureVocabulary.SourceIds.FindingsExternalEvents, "external-events", pass.Timeout),
            token => EvaluateExternalEventsAsync(pass.Now, pass.Findings, token), cancellationToken).ConfigureAwait(false);
        var notificationSource = _notificationCheckHealth?.Evaluate(pass.Now, pass.Findings);

        var layerDrift = drift.Succeeded && drift.Value is not null
            ? drift.Value
            : new LayerSourceDriftEvaluation(UnavailableSource(LayerSourceDriftSourceId, LayerSourceDriftBackendId), new HashSet<string>());
        return new ExtendedRuleResults
        {
            SelfChecks = selfChecks,
            CacheSource = cache.Succeeded ? cache.Value : UnavailableSource(EvidencePostureVocabulary.SourceIds.FindingsCacheObservability, "cache-observability"),
            CatalogSource = catalog.Succeeded && catalog.Value is not null
                ? catalog.Value
                : UnavailableSource(EvidencePostureVocabulary.SourceIds.FindingsCatalogRollbacks, "catalog-activation-watches"),
            LayerDriftSource = layerDrift.Source,
            UncheckedFindingIds = layerDrift.UncheckedFindingIds,
            ExternalSource = external.Succeeded ? external.Value : UnavailableSource(EvidencePostureVocabulary.SourceIds.FindingsExternalEvents, "postgres-ops-external-events"),
            NotificationSource = notificationSource,
        };
    }

    private static List<EvidenceSourceEnvelope> CollectStoreSources(
        CoreRuleResults core,
        ExtendedRuleResults extra)
    {
        var sources = new List<EvidenceSourceEnvelope> { core.FailedJobSource, core.WorkflowSource, extra.CatalogSource, extra.LayerDriftSource };
        if (extra.CacheSource is not null) sources.Add(extra.CacheSource);
        if (extra.SelfChecks is not null) sources.AddRange(extra.SelfChecks.Sources);
        if (extra.ExternalSource is not null) sources.Add(extra.ExternalSource);
        if (extra.NotificationSource is not null) sources.Add(extra.NotificationSource);
        return sources;
    }

    private async Task<OpsSelfCheckEvaluation?> EvaluateSelfChecksIsolatedAsync(
        DateTimeOffset now,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (_selfChecks is null)
        {
            return null;
        }

        var outcome = await ReadWithIsolationAsync(
                new IsolatedSourceRead(OpsSelfChecks.CollectionRule, "self-checks", timeout),
                _selfChecks.EvaluateWithEvidenceAsync,
                cancellationToken)
            .ConfigureAwait(false);
        return outcome.Succeeded ? outcome.Value : BuildUnavailableSelfCheckEvaluation(now);
    }

    private Task<SourceReadOutcome<bool>> RunWithIsolationAsync(
        IsolatedSourceRead target,
        Func<CancellationToken, Task> read,
        CancellationToken cancellationToken)
        => ReadWithIsolationAsync(target, async token =>
        {
            await read(token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    private async Task<SourceReadOutcome<T>> ReadWithIsolationAsync<T>(
        IsolatedSourceRead target,
        Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(target.Timeout);
        try
        {
            var value = await read(budget.Token).ConfigureAwait(false);
            if (target.ResetMode == LedgerResetMode.OnSuccess)
            {
                _collectionLedger.RecordNoFailure(target.SourceId);
            }

            return new SourceReadOutcome<T> { Succeeded = true, Value = value };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = ex is OperationCanceledException
                ? new OpsFindingsReadFailure(target.ComponentId, nameof(TimeoutException))
                : OpsFindingsReadFailure.From(target.ComponentId, ex);
            _collectionLedger.RecordFailure(target.SourceId, failure, _clock.GetUtcNow());
            return new SourceReadOutcome<T> { Succeeded = false };
        }
    }

    private enum LedgerResetMode
    {
        OnSuccess,
        ManagedByReader,
    }

    private readonly record struct IsolatedSourceRead(string SourceId, string ComponentId, TimeSpan Timeout)
    {
        public LedgerResetMode ResetMode { get; init; } = LedgerResetMode.OnSuccess;

        public static IsolatedSourceRead Managed(string sourceId, string componentId, TimeSpan timeout)
            => new(sourceId, componentId, timeout) { ResetMode = LedgerResetMode.ManagedByReader };
    }

    private static EvidenceSourceEnvelope UnavailableSource(string sourceId, string backendId)
        => EvidencePostureFactory.Unavailable(
            sourceId,
            EvidencePostureVocabulary.BackendKinds.DurableStore,
            backendId,
            EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
            maximumAge: SignalValidity);

    private static OpsSelfCheckEvaluation BuildUnavailableSelfCheckEvaluation(DateTimeOffset now)
    {
        var sources = OpsSelfChecks.SourceIdByRule.Values
            .Select(sourceId => EvidencePostureFactory.Unavailable(
                sourceId,
                EvidencePostureVocabulary.BackendKinds.InProcess,
                sourceId,
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                maximumAge: SignalValidity))
            .ToArray();
        var finding = new OpsFinding
        {
            Id = OpsFindingId.Create(OpsSelfChecks.CollectionRule, new OpsFindingSubject { WorkloadId = "self-checks" }),
            Rule = OpsSelfChecks.CollectionRule,
            Severity = OpsFindingSeverity.Warning,
            Title = "A scheduled health check could not finish",
            Explanation = "The self-check pass failed or timed out. Other findings were still evaluated; this check will retry on its next run.",
            DetectedAt = now,
            Subject = new OpsFindingSubject { WorkloadId = "self-checks" },
            EvidenceRefs = [OpsSelfChecks.CollectionRule],
        };
        return new OpsSelfCheckEvaluation([finding], sources);
    }

    private sealed class EvaluationPass
    {
        public required DateTimeOffset Now { get; init; }
        public required OpsFindingsOptions Options { get; init; }
        public required TimeSpan Timeout { get; init; }
        public required List<OpsFinding> Findings { get; init; }
        public OpsFindingsStoreCollection? WorkflowCollection { get; init; }
        public IReadOnlyList<OpsManagedTargetHealthView> ManagedTargets { get; set; } = [];
    }

    private sealed class CoreRuleResults
    {
        public required bool PreflightFailed { get; init; }
        public required bool GpQueueFailed { get; init; }
        public required bool RollupDegraded { get; init; }
        public required EvidenceSourceEnvelope FailedJobSource { get; init; }
        public required EvidenceSourceEnvelope WorkflowSource { get; init; }
    }

    private sealed class ExtendedRuleResults
    {
        public OpsSelfCheckEvaluation? SelfChecks { get; init; }
        public EvidenceSourceEnvelope? CacheSource { get; init; }
        public required EvidenceSourceEnvelope CatalogSource { get; init; }
        public required EvidenceSourceEnvelope LayerDriftSource { get; init; }
        public required IReadOnlySet<string> UncheckedFindingIds { get; init; }
        public EvidenceSourceEnvelope? ExternalSource { get; init; }
        public EvidenceSourceEnvelope? NotificationSource { get; init; }
    }

    private sealed class PostureReadStatus
    {
        public required bool RollupDegraded { get; init; }
        public required bool PreflightFailed { get; init; }
        public required bool GpQueueFailed { get; init; }
        public required EvidenceSourceEnvelope AlertSource { get; init; }
        public required IReadOnlyList<EvidenceSourceEnvelope> StoreSources { get; init; }
        public required IReadOnlyList<OpsManagedTargetHealthView> ManagedTargets { get; init; }
    }

    private sealed class SourceReadOutcome<T>
    {
        public required bool Succeeded { get; init; }
        public T? Value { get; init; }
    }
}

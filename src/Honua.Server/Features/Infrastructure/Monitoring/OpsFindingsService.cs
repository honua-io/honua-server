// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Operations.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService : IOpsFindingsEvidenceSource
{
    internal const string ManagedComposeReleaseEvidence = "compose-executor:live-revision";

    internal const string RuleManagedComposeService = "managed-compose-service-unhealthy";

    internal const string RequestedByAgent = "ops-findings";

    internal const string RuleAlertDispatchBacklog = "alert-dispatch-backlog";
    internal const string RuleAlertDispatchChannelFailure = "alert-dispatch-channel-failure";
    internal const string RuleAlertDeliveryDegraded = "alert-delivery-degraded";
    internal const string RulePlatformReleaseSkew = "platform-release-skew";
    internal const string RulePendingContractMigrations = "pending-contract-migrations";
    internal const string RuleGpQueueDepth = "gp-queue-depth";
    internal const string RuleDeployManualIntervention = "deploy-manual-intervention";
    internal const string RuleLocalBackendSubstrate = "local-backend-substrate-incompatible";
    internal const string RuleDbBoundedAdmissionPressure = "db-bounded-admission-pressure";
    internal const string RuleServingLatencySlo = "serving-latency-slo-breach";
    internal const string RulePlatformReleaseRuntimeDivergence = "platform-release-runtime-divergence";
    internal const string RuleCdnPurgeBudget = "cdn-purge-budget";

    // BackendName of the in-process baseline batch backend (which reports a KubernetesJob target kind).
    private const string InProcessLocalBackendName = "local";

    private const string WorkflowOperationStoreBackendId = "workflow-operation-store";
    private const string ManualInterventionComponentId = "manual-intervention-deploy-operations";
    private const int ManualInterventionPageSize = 200;
    private const int ManualInterventionMaxPages = 5;

    private readonly IOptionsMonitor<OpsFindingsOptions> _options;
    private readonly IOptionsMonitor<ControlPlaneOptions> _controlPlaneOptions;
    private readonly IAlertDispatchHealth _alertHealth;
    private readonly IDeployPreflightProbe _deployProbe;
    private readonly List<IBatchComputeBackend> _batchBackends;
    private readonly Func<string, string?> _environmentAccessor;
    private readonly IOperationGateway? _gateway;
    private readonly IWorkflowOperationStore? _workflowStore;
    private readonly IExecutionJobStore? _jobStore;
    private readonly IOpsDatabasePressureSignal? _databasePressureSignal;
    private readonly IRuntimeTunableAdmissionGate? _admissionGate;
    private readonly IOpsHealthRollupStore? _rollupStore;
    private readonly IOpsExternalEventStore? _externalEventStore;
    private readonly OpsFindingsCollectionLedger _collectionLedger;
    private readonly TimeProvider _clock;
    private readonly IManagedComposeObserver? _managedComposeObserver;
    private readonly OpsSelfChecks? _selfChecks;
    private readonly IAlertDeliveryHealthTracker? _deliveryHealth;
    private readonly ICdnPurgeBudget? _cdnPurgeBudget;

    // A signal older than this window cannot authorize a proposal.
    private static readonly TimeSpan SignalValidity = TimeSpan.FromMinutes(5);

    public OpsFindingsService(
        IOptionsMonitor<OpsFindingsOptions> options,
        IOptionsMonitor<ControlPlaneOptions> controlPlaneOptions,
        IAlertDispatchHealth alertHealth,
        IDeployPreflightProbe deployProbe,
        IEnumerable<IBatchComputeBackend>? batchBackends = null,
        Func<string, string?>? environmentAccessor = null,
        IOperationGateway? gateway = null,
        IWorkflowOperationStore? workflowStore = null,
        IExecutionJobStore? jobStore = null,
        OpsFindingsExtendedSignals? extendedSignals = null)
    {
        _managedComposeObserver = extendedSignals?.ManagedComposeObserver;
        _selfChecks = extendedSignals?.SelfChecks;
        _deliveryHealth = extendedSignals?.DeliveryHealth;
        _cdnPurgeBudget = extendedSignals?.CdnPurgeBudget;
        _cacheObservability = extendedSignals?.CacheObservability;
        _options = options;
        _controlPlaneOptions = controlPlaneOptions;
        _alertHealth = alertHealth;
        _deployProbe = deployProbe;
        _batchBackends = batchBackends?.ToList() ?? [];
        _environmentAccessor = environmentAccessor ?? SubstrateProfileResolver.ReadEnvironment;
        _gateway = gateway;
        _workflowStore = workflowStore;
        _jobStore = jobStore;
        _databasePressureSignal = extendedSignals?.DatabasePressureSignal;
        _admissionGate = extendedSignals?.AdmissionGate;
        _catalogActivationWatches = extendedSignals?.CatalogActivationWatches;
        _rollupStore = extendedSignals?.RollupStore;
        _externalEventStore = extendedSignals?.ExternalEventStore;
        _collectionLedger = extendedSignals?.CollectionLedger ?? new OpsFindingsCollectionLedger();
        _clock = extendedSignals?.TimeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<OpsFinding>> EvaluateAsync(CancellationToken cancellationToken = default)
        => (await EvaluateWithEvidenceAsync(cancellationToken).ConfigureAwait(false)).Findings;

    public async Task<OpsFindingsEvaluation> EvaluateWithEvidenceAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        var options = _options.CurrentValue;
        var findings = new List<OpsFinding>();

        var managedTargets = _managedComposeObserver is null ? []
            : await _managedComposeObserver.ReadAsync(cancellationToken).ConfigureAwait(false);
        EvaluateManagedComposeServices(now, managedTargets, findings);
        var alertObservation = _alertHealth.LastObservation;
        var alertSource = BuildAlertDispatchSource(alertObservation);
        // The workflow store's posture is derived from the reads the deployment rules perform below,
        // never from the store merely being registered.
        var workflowCollection = _workflowStore is null
            ? null
            : new OpsFindingsStoreCollection(
                EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                WorkflowOperationStoreBackendId,
                _clock);
        EvaluateAlertDispatchBacklog(now, options, findings, alertObservation?.Backlog);
        EvaluateAlertDispatchChannelFailures(now, options, findings, alertObservation?.Backlog);
        EvaluateAlertDeliveryHealth(now, findings);
        EvaluateLocalBackendSubstrate(now, findings);
        EvaluatePlatformReleaseSkew(now, findings);
        EvaluateDbBoundedAdmissionPressure(now, options, findings);
        EvaluateAnonymousAdmissionPressure(now, findings);
        await EvaluatePendingContractMigrationsAsync(now, findings, cancellationToken).ConfigureAwait(false);
        await EvaluateGpQueueDepthAsync(now, options, findings, cancellationToken).ConfigureAwait(false);
        await EvaluateFailedJobsAsync(now, findings, cancellationToken).ConfigureAwait(false);
        await EvaluateDeployManualInterventionAsync(now, findings, workflowCollection, cancellationToken).ConfigureAwait(false);
        var rollupDegraded = await EvaluateServingLatencySloAsync(now, options, findings, cancellationToken).ConfigureAwait(false);
        await EvaluatePlatformReleaseRuntimeDivergenceAsync(now, findings, workflowCollection, managedTargets, cancellationToken).ConfigureAwait(false);
        var selfCheckEvaluation = _selfChecks is null ? null
            : await _selfChecks.EvaluateWithEvidenceAsync(cancellationToken).ConfigureAwait(false);
        if (selfCheckEvaluation is not null)
        {
            findings.AddRange(selfCheckEvaluation.Findings);
        }
        var cacheSource = await EvaluateCacheSignalsAsync(new CacheEvaluationContext(now, options, findings), cancellationToken).ConfigureAwait(false);
        var catalogSource = await EvaluateCatalogRollbacksAsync(findings, cancellationToken).ConfigureAwait(false);
        var workflowSource = workflowCollection?.Publish(_collectionLedger, SignalValidity)
            ?? EvidencePostureFactory.NotConfigured(
                EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                WorkflowOperationStoreBackendId);

        var storeSources = new List<EvidenceSourceEnvelope> { workflowSource, catalogSource };
        if (cacheSource is not null) storeSources.Add(cacheSource);
        if (selfCheckEvaluation is not null)
        {
            storeSources.AddRange(selfCheckEvaluation.Sources);
        }
        var externalSource = await EvaluateExternalEventsAsync(now, findings, cancellationToken).ConfigureAwait(false);
        if (externalSource is not null)
        {
            storeSources.Add(externalSource);
        }

        return CreateEvaluation(now, findings,
            BuildEvidencePosture(now, options, rollupDegraded, alertSource, storeSources, managedTargets));
    }

    private static OpsFindingsEvaluation CreateEvaluation(
        DateTimeOffset now, IReadOnlyList<OpsFinding> findings, EvidencePosture posture)
        => new()
        {
            EvaluatedAt = now,
            // Most urgent first; stable ordering by rule then id keeps output deterministic.
            Findings = findings
                .OrderByDescending(f => (int)f.Severity)
                .ThenBy(f => f.Rule, StringComparer.Ordinal)
                .ThenBy(f => f.Id, StringComparer.Ordinal)
                .ToList(),
            Posture = posture,
        };

    private EvidencePosture BuildEvidencePosture(
        DateTimeOffset now,
        OpsFindingsOptions options,
        bool rollupDegraded,
        EvidenceSourceEnvelope alertSource,
        IReadOnlyList<EvidenceSourceEnvelope> storeSources,
        IReadOnlyList<OpsManagedTargetHealthView> managedTargets)
    {
        List<EvidenceSourceEnvelope> sections =
        [
            alertSource,
            EvidencePostureFactory.Complete(
                EvidencePostureVocabulary.SourceIds.FindingsControlPlane,
                EvidencePostureVocabulary.BackendKinds.ConfigProjection,
                "control-plane-options",
                now,
                SignalValidity),
            EvidencePostureFactory.Complete(
                EvidencePostureVocabulary.SourceIds.FindingsDeployPreflight,
                EvidencePostureVocabulary.BackendKinds.InProcess,
                "deploy-preflight-probe",
                now,
                SignalValidity),
            BuildStoreSource(
                EvidencePostureVocabulary.SourceIds.FindingsGpQueue,
                "execution-job-store",
                _jobStore is not null,
                now),
            .. storeSources,
            BuildAdmissionPressureSource(now),
            BuildServingLatencyRollupSource(now, options, rollupDegraded),
            BuildStoreSource(
                EvidencePostureVocabulary.SourceIds.FindingsDatabasePressure,
                "database-pressure-signal",
                _databasePressureSignal is not null,
                now),
            BuildStoreSource(
                EvidencePostureVocabulary.SourceIds.FindingsBatchBackends,
                "batch-compute-backends",
                _batchBackends.Count > 0,
                now,
                EvidencePostureVocabulary.BackendKinds.InProcess),
        ];

        if (managedTargets.Count > 0) sections.Add(ManagedComposeObserver.Source(managedTargets));
        var validated = sections.Select(source => EvidencePostureFactory.Validate(source, now)).ToArray();
        var aggregate = EvidencePostureFactory.Aggregate(
            EvidencePostureVocabulary.SourceIds.Findings,
            "ops-findings-engine",
            SignalValidity,
            validated);

        return EvidencePostureFactory.Build(now, [aggregate, .. validated]);
    }

    private static void EvaluateManagedComposeServices(DateTimeOffset now,
        IReadOnlyList<OpsManagedTargetHealthView> targets, List<OpsFinding> findings)
    {
        foreach (var target in targets)
        {
            var services = target.Available ? target.Services : [new OpsHealthCheckEntryView
            {
                Name = "executor", Status = "Unknown", Description = "Managed stack observation is unavailable.", DurationMs = 0
            }];
            foreach (var service in services.Where(service => service.Status != "Healthy"))
            {
                var subject = new OpsFindingSubject { TargetId = target.TargetId, WorkloadId = service.Name };
                findings.Add(new OpsFinding
                {
                    Id = OpsFindingId.Create(RuleManagedComposeService, subject)
                        + (target.ServiceIncarnations.TryGetValue(service.Name, out var incarnation) ? ":" + incarnation : string.Empty),
                    Rule = RuleManagedComposeService,
                    Severity = service.Status == "Unhealthy" ? OpsFindingSeverity.Critical : OpsFindingSeverity.Warning,
                    Title = $"Managed Compose service '{service.Name}' is {service.Status.ToLowerInvariant()}",
                    Explanation = service.Description ?? "Managed service readback is incomplete.",
                    DetectedAt = now,
                    Subject = subject,
                    EvidenceRefs = [$"compose-target:{target.TargetId}", $"compose-service:{service.Name}"],
                    RecommendedAction = service.Status == "Unhealthy" ? new OpsFindingRecommendedAction
                    {
                        Kind = OperationClass.AdminConfigChange,
                        ActionDiscriminator = OpsActionNames.ComposeRestartService,
                        AutoSafe = false,
                        Summary = $"Restart managed service '{service.Name}' after separate-principal approval.",
                        Reason = $"Managed service '{service.Name}' is down or unready.",
                        ExecutionPayload = OpsActionExecutionPayloads.RestartComposeService(target.TargetId, service.Name)
                    } : null
                });
            }
        }
    }

    private EvidenceSourceEnvelope BuildAlertDispatchSource(AlertDispatchObservation? observation)
    {
        const string BackendId = "alert-dispatch-store";
        if (!_alertHealth.IsDispatcherEnabled)
        {
            return EvidencePostureFactory.NotConfigured(
                EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                BackendId);
        }

        if (_alertHealth.IsStoragePollFailing)
        {
            // The dispatcher is enabled but its most recent pass could not reach the backlog store:
            // whatever backlog is cached is unverified, so it cannot authorize an action.
            return EvidencePostureFactory.Unavailable(
                EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                BackendId,
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                observedAt: observation?.ObservedAt,
                lastSuccessfulAt: observation?.ObservedAt,
                maximumAge: SignalValidity);
        }

        return observation?.ObservedAt is { } lastPollAt
            ? EvidencePostureFactory.Complete(
                EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                BackendId,
                lastPollAt,
                SignalValidity)
            : EvidencePostureFactory.Unavailable(
                EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                BackendId,
                EvidencePostureVocabulary.ReasonCodes.NeverSucceeded,
                maximumAge: SignalValidity);
    }

    private EvidenceSourceEnvelope BuildServingLatencyRollupSource(
        DateTimeOffset now,
        OpsFindingsOptions options,
        bool rollupDegraded)
    {
        const string BackendId = "ops-health-rollup-store";
        if (_rollupStore is null)
        {
            return EvidencePostureFactory.NotConfigured(
                EvidencePostureVocabulary.SourceIds.FindingsServingLatencyRollup,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                BackendId);
        }

        if (rollupDegraded)
        {
            return EvidencePostureFactory.Unavailable(
                EvidencePostureVocabulary.SourceIds.FindingsServingLatencyRollup,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                BackendId,
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                maximumAge: SignalValidity);
        }

        return EvidencePostureFactory.Complete(
            EvidencePostureVocabulary.SourceIds.FindingsServingLatencyRollup,
            EvidencePostureVocabulary.BackendKinds.DurableStore,
            BackendId,
            now,
            SignalValidity,
            new EvidenceSourceCoverage
            {
                RequestedFrom = now - ServingLatencyBreachDetector.ReadWindow(options),
                RequestedTo = now,
            });
    }

    private static EvidenceSourceEnvelope BuildStoreSource(
        string sourceId,
        string backendId,
        bool configured,
        DateTimeOffset now,
        string backendKind = EvidencePostureVocabulary.BackendKinds.DurableStore)
        => configured
            ? EvidencePostureFactory.Complete(sourceId, backendKind, backendId, now, SignalValidity)
            : EvidencePostureFactory.NotConfigured(sourceId, backendKind, backendId);

    public Task<OpsFindingProposalResult> ProposeAsync(
        string findingId,
        string? rootProvisioningOperationId = null,
        CancellationToken cancellationToken = default)
        => SubmitFindingAsync(new FindingSubmissionRequest(findingId, rootProvisioningOperationId, FindingSubmission.Proposal), cancellationToken);

    internal Task<OpsFindingProposalResult> RemediateAsync(
        string findingId,
        CancellationToken cancellationToken = default)
        => SubmitFindingAsync(new FindingSubmissionRequest(findingId, null, FindingSubmission.BackgroundRemediation), cancellationToken);

    private enum FindingSubmission
    {
        Proposal,
        BackgroundRemediation,
    }

    private sealed record FindingSubmissionRequest(string FindingId, string? RootProvisioningOperationId, FindingSubmission Origin);

    private async Task<OpsFindingProposalResult> SubmitFindingAsync(
        FindingSubmissionRequest submission,
        CancellationToken cancellationToken)
    {
        var findingId = submission.FindingId;
        var rootProvisioningOperationId = submission.RootProvisioningOperationId;
        var root = RootProvisioningOperationIds.Normalize(rootProvisioningOperationId);
        OpsFindingProposalResult WithRoot(OpsFindingProposalResult result)
            => result with { RootProvisioningOperationId = root };

        if (string.IsNullOrWhiteSpace(findingId))
        {
            return WithRoot(new OpsFindingProposalResult { Status = OpsFindingProposalStatus.FindingNotFound, FindingId = findingId ?? string.Empty });
        }

        var evaluation = await EvaluateWithEvidenceAsync(cancellationToken).ConfigureAwait(false);
        var finding = evaluation.Findings.FirstOrDefault(f => string.Equals(f.Id, findingId, StringComparison.Ordinal));
        if (finding is null)
        {
            return WithRoot(new OpsFindingProposalResult { Status = OpsFindingProposalStatus.FindingNotFound, FindingId = findingId });
        }

        if (finding.Subject.OperationId is { Length: > 0 } linkedOperationId && _workflowStore is not null)
        {
            var linked = await _workflowStore.GetAsync(linkedOperationId, cancellationToken).ConfigureAwait(false);
            root = RootProvisioningOperationIds.AlignWithRecord(linked?.RootProvisioningOperationId, root);
        }

        if (finding.RecommendedAction is null)
        {
            return WithRoot(new OpsFindingProposalResult { Status = OpsFindingProposalStatus.NoRecommendedAction, FindingId = findingId });
        }

        // Evidence integrity precedes both the deterministic auto-safe policy and gateway lookup, so
        // an incomplete source makes zero gateway/actuator calls. The posture comes from the same
        // evaluation pass that produced the finding and is derived from the signals the rule read.
        if (!OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, finding, out var requiredSources))
        {
            return WithRoot(new OpsFindingProposalResult
            {
                Status = OpsFindingProposalStatus.Blocked,
                FindingId = findingId,
                Message = "evidencePostureNotActionable",
            });
        }

        // The operation gateway requires the durable control-plane graph and its system database.
        // Without it findings still evaluate, but recommended fixes cannot be routed for approval.
        if (_gateway is null)
        {
            return WithRoot(new OpsFindingProposalResult
            {
                Status = OpsFindingProposalStatus.GatewayUnavailable,
                FindingId = findingId,
                Message = "The durable control-plane operation gateway is unavailable "
                    + "(it requires a configured system database); the recommended action cannot be proposed.",
            });
        }

        var action = finding.RecommendedAction;
        var request = new OperationGatewayRequest
        {
            Kind = action.Kind,
            ActionDiscriminator = action.ActionDiscriminator,
            RequestedByAgent = RequestedByAgent,
            Reason = action.Reason,
            ExecutionPayload = action.ExecutionPayload,
            // Idempotency-keyed on the deterministic finding id so re-proposing the same live
            // condition folds onto the same gateway operation rather than spawning duplicates.
            IdempotencyKey = findingId,
            RootProvisioningOperationId = root,
            AutonomyContext = new OperationGatewayAutonomyContext
            {
                FindingId = finding.Id,
                Rule = finding.Rule,
                Severity = finding.Severity,
                ActionDiscriminator = action.ActionDiscriminator,
                ActionMarkedAutoSafe = action.AutoSafe,
                BlastRadius = Math.Max(1, action.BlastRadius),
                // Bounded, secret-free evidence reference: source id, observation time, completeness.
                EvidenceRefs = finding.EvidenceRefs.Concat(requiredSources
                    .OrderBy(source => source.SourceId, StringComparer.Ordinal)
                    .Select(source => $"evidence:{source.SourceId}:{source.ObservedAt:O}:{source.Completeness}")).ToArray(),
            },
        };

        var result = submission.Origin == FindingSubmission.BackgroundRemediation
            ? await (_gateway as IOpsRemediationGateway
                ?? throw new InvalidOperationException("The gateway does not support server remediation."))
                .RouteRemediationAsync(request, cancellationToken).ConfigureAwait(false)
            : await _gateway.RouteAsync(request, cancellationToken).ConfigureAwait(false);

        return WithRoot(new OpsFindingProposalResult
        {
            Status = MapOutcome(result.Outcome),
            FindingId = findingId,
            ProposalId = result.ProposalId,
            ExecutionOperationId = result.ExecutionOperationId,
            Message = result.Message,
        });
    }

    private static OpsFindingProposalStatus MapOutcome(OperationGatewayOutcome outcome) => outcome switch
    {
        OperationGatewayOutcome.Executed => OpsFindingProposalStatus.Executed,
        OperationGatewayOutcome.ProposalCreated => OpsFindingProposalStatus.ProposalCreated,
        OperationGatewayOutcome.Blocked => OpsFindingProposalStatus.Blocked,
        OperationGatewayOutcome.Failed => OpsFindingProposalStatus.Failed,
        OperationGatewayOutcome.RolledBack => OpsFindingProposalStatus.RolledBack,
        OperationGatewayOutcome.Indeterminate => OpsFindingProposalStatus.Indeterminate,
        OperationGatewayOutcome.Canceled => OpsFindingProposalStatus.Canceled,
        _ => OpsFindingProposalStatus.NotSupported,
    };

    // Rule (a): alert-dispatch backlog / dead-letters over threshold. Dead-letters carry a real
    // recommended action now that the ops-action registry has a redrive actuator: re-enqueue
    // the dead-lettered rows for redelivery. A pending-only backlog (not yet dead-lettered) stays
    // informational — there is no safe automatic fix for deliveries that are merely lagging.
    private void EvaluateAlertDispatchBacklog(DateTimeOffset now, OpsFindingsOptions options, List<OpsFinding> findings, AlertDispatchBacklog? backlog)
    {
        if (!_alertHealth.IsDispatcherEnabled || backlog is null)
        {
            return;
        }

        var deadLettersOverThreshold = backlog.DeadLetteredCount >= options.AlertDispatchDeadLetterThreshold;
        var backlogOverThreshold = backlog.PendingCount >= options.AlertDispatchPendingBacklogThreshold;
        if (!deadLettersOverThreshold && !backlogOverThreshold)
        {
            return;
        }

        var subject = new OpsFindingSubject { Channel = "alert-dispatch" };
        var severity = deadLettersOverThreshold ? OpsFindingSeverity.Critical : OpsFindingSeverity.Warning;

        OpsFindingRecommendedAction? action = null;
        string explanation;
        if (deadLettersOverThreshold)
        {
            var redriveCount = (int)Math.Clamp(backlog.DeadLetteredCount, 1, 500);
            action = new OpsFindingRecommendedAction
            {
                Kind = OperationClass.AdminConfigChange,
                ActionDiscriminator = OpsActionNames.RedriveDeadLetters,
                Summary = $"Redrive up to {redriveCount} dead-lettered alert dispatch row(s) for redelivery.",
                ExecutionPayload = OpsActionExecutionPayloads.RedriveDeadLetters(redriveCount),
                Reason = $"The alert dispatcher has {backlog.DeadLetteredCount} dead-lettered notification(s) that exhausted retries.",
                AutoSafe = false,
                BlastRadius = redriveCount,
            };
            explanation = $"The alert dispatcher has {backlog.DeadLetteredCount} dead-lettered notification(s) that exhausted retries and require operator triage (pending backlog {backlog.PendingCount}). Redriving re-enqueues them for redelivery; channel-attributed failures also produce a scoped isolation finding whose pause action remains approval-gated.";
        }
        else
        {
            explanation = $"The alert dispatcher pending backlog is {backlog.PendingCount}, at or above the configured threshold of {options.AlertDispatchPendingBacklogThreshold}. Deliveries are lagging; check channel throughput and downstream availability. No automatic action is offered because a pending (not yet dead-lettered) backlog has no safe redrive target.";
        }

        findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RuleAlertDispatchBacklog, subject),
            Rule = RuleAlertDispatchBacklog,
            Severity = severity,
            Title = deadLettersOverThreshold ? "Alert dispatch dead-letters require triage" : "Alert dispatch backlog is elevated",
            Explanation = explanation,
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = ["healthcheck:alert-dispatch", "GET /monitoring/health/comprehensive"],
            RecommendedAction = action,
        });
    }

    // Channel-scoped isolation stays deliberately approval-only. Dead-letter attribution is a
    // deterministic signal for the affected channel, but pausing delivery can suppress alerts and
    // therefore must never inherit the redrive action's autonomous safety classification.
    private void EvaluateAlertDispatchChannelFailures(
        DateTimeOffset now,
        OpsFindingsOptions options,
        List<OpsFinding> findings,
        AlertDispatchBacklog? backlog)
    {
        if (!_alertHealth.IsDispatcherEnabled || backlog is null)
        {
            return;
        }

        foreach (var channel in backlog.Channels
                     .Where(channel => channel.DeadLetteredCount >= options.AlertDispatchDeadLetterThreshold)
                     .OrderBy(channel => channel.ChannelType))
        {
            var channelName = channel.ChannelType.ToExternalName();
            var subject = new OpsFindingSubject { Channel = channelName };
            var boundedActiveCount = Math.Min(channel.PendingCount, int.MaxValue)
                + Math.Min(channel.RetryingCount, int.MaxValue)
                + Math.Min(channel.DeadLetteredCount, int.MaxValue);
            OpsFindingRecommendedAction? action = null;
            if (!channel.IsPaused)
            {
                action = new OpsFindingRecommendedAction
                {
                    Kind = OperationClass.AdminConfigChange,
                    ActionDiscriminator = OpsActionNames.PauseChannel,
                    Summary = $"Pause the failing {channelName} alert channel while delivery is investigated.",
                    ExecutionPayload = OpsActionExecutionPayloads.PauseChannel(channelName),
                    Reason = $"The {channelName} channel has {channel.DeadLetteredCount} dead-lettered notification(s).",
                    AutoSafe = false,
                    BlastRadius = (int)Math.Clamp(boundedActiveCount, 1, int.MaxValue),
                };
            }

            var pauseState = channel.IsPaused
                ? "The channel is already paused, so no additional action is proposed."
                : "Pausing is approval-gated because it suppresses delivery; healthy channels remain active.";
            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleAlertDispatchChannelFailure, subject),
                Rule = RuleAlertDispatchChannelFailure,
                Severity = OpsFindingSeverity.Critical,
                Title = $"Alert delivery is failing on {channelName}",
                Explanation = $"The {channelName} channel has {channel.DeadLetteredCount} dead-lettered, "
                    + $"{channel.RetryingCount} retrying, and {channel.PendingCount} pending notification(s). {pauseState}",
                DetectedAt = now,
                Subject = subject,
                EvidenceRefs =
                [
                    "GET /api/v1/admin/observability/ops-health",
                    $"alert-dispatch-channel:{channelName}",
                ],
                RecommendedAction = action,
            });
        }
    }

    private void EvaluateAlertDeliveryHealth(DateTimeOffset now, List<OpsFinding> findings)
    {
        if (_deliveryHealth is null)
        {
            return;
        }

        foreach (var sink in _deliveryHealth.GetSummary().Sinks
                     .Where(static s => s.Status != AlertSinkHealthStatus.Healthy))
        {
            var channelName = sink.Channel.ToExternalName();
            var subject = new OpsFindingSubject { Channel = channelName };
            var severity = sink.Status is AlertSinkHealthStatus.Unhealthy or AlertSinkHealthStatus.Misconfigured
                ? OpsFindingSeverity.Critical
                : OpsFindingSeverity.Warning;
            var failureReason = sink.LastFailureClass ?? "delivery-failed";
            var title = sink.Status == AlertSinkHealthStatus.Misconfigured
                ? $"Alert sink {channelName} is misconfigured"
                : $"Alert delivery is degraded on {channelName}";
            var explanation = sink.Status == AlertSinkHealthStatus.Misconfigured
                ? $"The {channelName} alert sink failed configuration self-check (status: misconfigured). Review sink configuration without exposing credentials."
                : $"The {channelName} alert sink recorded {sink.ConsecutiveFailureCount} consecutive failure(s) ({sink.RecentFailureCount} total, last class: {failureReason}).";

            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleAlertDeliveryDegraded, subject),
                Rule = RuleAlertDeliveryDegraded,
                Severity = severity,
                Title = title,
                Explanation = explanation,
                DetectedAt = sink.LastFailureAt ?? now,
                Subject = subject,
                EvidenceRefs = [$"alert-sink-health:{channelName}"],
                RecommendedAction = null,
            });
        }
    }

    // Rule (f): database connection-pool pressure (utilization and/or acquisition timeouts over
    // threshold). Carries a db.tune_bounded_admission action ONLY when the runtime-tunable admission
    // gate is registered (Postgres provider), has headroom to reduce below its current target, and the
    // pressure is measured downstream of the gate; otherwise informational.
    private void EvaluateDbBoundedAdmissionPressure(DateTimeOffset now, OpsFindingsOptions options, List<OpsFinding> findings)
    {
        if (_databasePressureSignal is null)
        {
            return;
        }

        var snapshot = _databasePressureSignal.GetSnapshot();
        var utilizationOverThreshold = snapshot.HasConnectionPoolUtilization
            && snapshot.ConnectionPoolUtilization >= options.DbPoolUtilizationThreshold;
        var timeoutsOverThreshold = snapshot.ConnectionAcquisitionTimeouts >= options.DbConnectionAcquisitionTimeoutThreshold;
        if (!utilizationOverThreshold && !timeoutsOverThreshold)
        {
            return;
        }

        var subject = new OpsFindingSubject();
        var evidence = new List<string> { "GET /api/v1/admin/observability/ops-health" };
        if (utilizationOverThreshold)
        {
            evidence.Add($"db-pool-utilization:{snapshot.ConnectionPoolUtilization:F2}");
        }

        if (timeoutsOverThreshold)
        {
            evidence.Add($"db-acquisition-timeouts:{snapshot.ConnectionAcquisitionTimeouts}");
        }

        var utilizationText = snapshot.HasConnectionPoolUtilization
            ? snapshot.ConnectionPoolUtilization.ToString("P0", System.Globalization.CultureInfo.InvariantCulture)
            : "unavailable";

        OpsFindingRecommendedAction? action = null;
        string noActionReason = string.Empty;
        if (_admissionGate is null)
        {
            noActionReason = " No automatic action is offered because the bounded database admission gate is unavailable for the active data provider.";
        }
        else if (snapshot.Basis == DatabasePressureBasis.AdmissionLimit)
        {
            noActionReason = " No automatic action is offered because this pressure is measured against the admission limit itself, so lowering the limit would only raise it. Check database capacity and slow queries.";
        }
        else
        {
            var tuned = Math.Max(
                _admissionGate.MinLimit,
                (int)Math.Floor(_admissionGate.CurrentLimit * (1.0 - options.DbBoundedAdmissionTuneDownFraction)));
            if (tuned >= _admissionGate.CurrentLimit)
            {
                noActionReason = " No automatic action is offered because the bounded admission gate is already at its configured minimum.";
            }
            else
            {
                action = new OpsFindingRecommendedAction
                {
                    Kind = OperationClass.AdminConfigChange,
                    ActionDiscriminator = OpsActionNames.TuneBoundedAdmission,
                    Summary = $"Tune the bounded database admission target down to {tuned} (from {_admissionGate.CurrentLimit}).",
                    ExecutionPayload = OpsActionExecutionPayloads.TuneBoundedAdmission(tuned),
                    Reason = $"Database connection-pool pressure is elevated (utilization {utilizationText}, acquisition timeouts {snapshot.ConnectionAcquisitionTimeouts}); lower this server task's bounded admission target for {_admissionGate.TuneDuration.TotalMinutes.ToString("0", System.Globalization.CultureInfo.InvariantCulture)} minutes to relieve pressure.",
                };
            }
        }

        findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RuleDbBoundedAdmissionPressure, subject),
            Rule = RuleDbBoundedAdmissionPressure,
            Severity = OpsFindingSeverity.Critical,
            Title = "Database connection-pool pressure is elevated",
            Explanation = $"Database connection-pool pressure is elevated (utilization {utilizationText}, acquisition timeouts {snapshot.ConnectionAcquisitionTimeouts}, acquisition failures {snapshot.ConnectionAcquisitionFailures}).{noActionReason}",
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = evidence,
            RecommendedAction = action,
        });
    }

    // Rule (a2): the single-host local batch-compute backend(s) are registered on a substrate they
    // cannot work on (serverless, or multi-node without a shared work dir). Critical — this is the
    // fail-closed operator signal that replaces the previous silent re-queue loop, where a job launched
    // on the local backend was observed as "process lost" from a node that never launched it and
    // re-queued with no indication that the backend is fundamentally incompatible with the substrate.
    private void EvaluateLocalBackendSubstrate(DateTimeOffset now, List<OpsFinding> findings)
    {
        var localBackends = _batchBackends
            .Where(static backend =>
                backend.TargetKind == BatchComputeTargetKind.LocalProcess
                || string.Equals(backend.BackendName, InProcessLocalBackendName, StringComparison.Ordinal))
            .ToList();
        if (localBackends.Count == 0)
        {
            return;
        }

        var substrate = _controlPlaneOptions.CurrentValue.Substrate;
        var effectiveProfile = SubstrateProfileResolver.ResolveEffectiveProfile(substrate, _environmentAccessor);
        var compatibility = LocalBatchComputeSubstrate.Evaluate(effectiveProfile, substrate.SharedWorkDir);
        if (compatibility.IsCompatible)
        {
            return;
        }

        var backendNames = string.Join(", ", localBackends.Select(static b => b.BackendName).OrderBy(static n => n, StringComparer.Ordinal));
        var subject = new OpsFindingSubject { Channel = "batch-compute" };

        findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RuleLocalBackendSubstrate, subject),
            Rule = RuleLocalBackendSubstrate,
            Severity = OpsFindingSeverity.Critical,
            Title = "Local batch backend cannot work on this substrate",
            Explanation = $"The local batch-compute backend(s) [{backendNames}] are registered, but the "
                + $"deployment substrate profile is '{effectiveProfile}'. {compatibility.Reason} Jobs targeting the "
                + "local backend will not run: route geoprocessing/import workloads to a remote batch backend, or "
                + "correct the substrate profile / configure a shared work directory. No automatic fix is offered "
                + "because the safe remediation is a deployment-topology decision.",
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = ["config:ControlPlane:Substrate", "GET /monitoring/health/comprehensive"],
            RecommendedAction = null,
        });
    }

    // Rule (b): platform-release skew (config-pin divergence). Informational, L1 guidance ONLY: a plane
    // element here explicitly pins an artifact that differs from the release, so the skew is
    // config-derived, not something a runtime action can clear — a redeploy would just be overridden by
    // the pin again. See RulePlatformReleaseRuntimeDivergence for the sibling rule that DOES offer a
    // runtime action, for targets that pin nothing and have simply not converged yet.
    private void EvaluatePlatformReleaseSkew(DateTimeOffset now, List<OpsFinding> findings)
    {
        var skew = PlatformReleaseSkewProjector.Build(_controlPlaneOptions.CurrentValue);

        if (!skew.ReleaseDeclared || skew.IsCoVersioned || skew.SkewedIds.Count == 0)
        {
            return;
        }

        var subject = new OpsFindingSubject { ReleaseVersion = skew.ReleaseVersion };
        var evidence = new List<string> { "GET /api/v1/admin/deploy/preflight?includeDiagnostics=true" };
        evidence.AddRange(skew.SkewedIds.Select(id => $"skewed:{id}"));

        findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RulePlatformReleaseSkew, subject),
            Rule = RulePlatformReleaseSkew,
            Severity = OpsFindingSeverity.Warning,
            Title = "Platform release is not co-versioned",
            Explanation = $"Declared platform release '{skew.ReleaseVersion}' is not co-versioned: {skew.SkewedIds.Count} plane(s) explicitly pin an artifact that diverges from the release ({string.Join(", ", skew.SkewedIds)}). This is L1 guidance only: a runtime action cannot clear config-derived skew, since the pinned configuration would simply re-assert itself on the next reconcile. Remove or update the explicit pin, then redeploy the plane to the release revision to restore co-versioning.",
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = evidence,
            RecommendedAction = null,
        });
    }

    // Rule (c): pending contract migrations blocking a coordinated deploy. Informational — explains the
    // expand -> deploy -> migrate -> contract discipline; contracting is an operator-sequenced step.
    private async Task EvaluatePendingContractMigrationsAsync(DateTimeOffset now, List<OpsFinding> findings, CancellationToken cancellationToken)
    {
        var snapshot = await _deployProbe
            .ProbeAsync(DeployPreflightProbe.BackgroundMigrationPlanMaxAge, cancellationToken)
            .ConfigureAwait(false);
        var migration = snapshot.Migration;
        if (!migration.HasPendingContractScripts && migration.PendingContractScripts.Count == 0)
        {
            return;
        }

        var subject = new OpsFindingSubject();
        var pending = migration.PendingContractScripts;
        var evidence = new List<string> { "GET /api/v1/admin/deploy/preflight?includeDiagnostics=true" };
        evidence.AddRange(pending.Select(script => $"contract-script:{script}"));

        findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RulePendingContractMigrations, subject),
            Rule = RulePendingContractMigrations,
            Severity = OpsFindingSeverity.Warning,
            Title = "Pending contract migrations block coordinated deploy",
            Explanation = $"{pending.Count} contract migration script(s) are pending, which holds coordinated-deploy readiness. Under the expand -> deploy -> migrate -> contract discipline, contract steps run only after the new code is fully rolled out and the prior schema is no longer read; run the pending contract migrations once the deploy is complete and verified. This is informational: contracting is an operator-sequenced step, not an automatic action.",
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = evidence,
            RecommendedAction = null,
        });
    }

    // Rule (d): GP queue depth sustained above threshold. Informational — surfaces a scale hint; there
    // is no safe automatic scale action to route in this slice.
    private async Task EvaluateGpQueueDepthAsync(DateTimeOffset now, OpsFindingsOptions options, List<OpsFinding> findings, CancellationToken cancellationToken)
    {
        if (_jobStore is null)
        {
            return;
        }

        var activeJobs = await _jobStore.ListActiveAsync(kind: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        var queueDepth = ControlPlaneTelemetry.ComputeQueueDepth(activeJobs);
        var totalActive = queueDepth.Sum(entry => entry.Count);
        if (totalActive < options.GpQueueDepthThreshold)
        {
            return;
        }

        var subject = new OpsFindingSubject();
        var breakdown = string.Join(", ", queueDepth.Select(entry => $"{entry.Status}/{entry.Backend}={entry.Count}"));

        findings.Add(new OpsFinding
        {
            Id = OpsFindingId.Create(RuleGpQueueDepth, subject),
            Rule = RuleGpQueueDepth,
            Severity = OpsFindingSeverity.Warning,
            Title = "Geoprocessing queue depth is high",
            Explanation = $"Active geoprocessing job depth is {totalActive} (queued/provisioning/running), at or above the configured threshold of {options.GpQueueDepthThreshold}. Breakdown by status/backend: {breakdown}. Consider scaling execution-worker capacity for the busiest backend; no automatic action is taken.",
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = ["metric:honua.execution.queue.depth"],
            RecommendedAction = null,
        });
    }

    // Rule (e): deploy operation stuck in ManualInterventionRequired. Critical. Offers a rollback
    // recommended action ONLY when a safe rollback target revision is derivable (the operation records
    // the revision it was moving away from); otherwise it is informational and says so.
    private async Task EvaluateDeployManualInterventionAsync(
        DateTimeOffset now,
        List<OpsFinding> findings,
        OpsFindingsStoreCollection? workflowCollection,
        CancellationToken cancellationToken)
    {
        if (_workflowStore is null || workflowCollection is null)
        {
            return;
        }

        // A failed read yields no finding and marks the source unavailable; it never reads as "no
        // deploy needs intervention" with complete evidence.
        var active = await workflowCollection.ReadAsync(
                "active-deploy-operations",
                token => _workflowStore.ListActiveAsync(WorkflowOperationKind.Deploy, token),
                cancellationToken)
            .ConfigureAwait(false);
        if (!active.Succeeded)
        {
            return;
        }

        var stuck = await ReadManualInterventionDeploysAsync(workflowCollection, cancellationToken).ConfigureAwait(false);
        if (stuck is null)
        {
            return;
        }

        var succeededByTarget = new Dictionary<string, OpsFindingsStoreRead<WorkflowOperationRecord?>>(StringComparer.Ordinal);
        foreach (var operation in stuck)
        {
            // A stuck deploy is not re-driven by the reconciler and has no rollback of its own; it is
            // resolved by a later deploy of the same target (typically the rollback this finding
            // proposes). Once one exists, the stale rollback payload must not be offered again.
            var targetId = operation.Deploy?.TargetId;
            if (!string.IsNullOrWhiteSpace(targetId))
            {
                var newerKnown = stuck.Concat(active.Value ?? [])
                    .Any(other => IsLaterDeployOfTarget(other, operation, targetId));
                if (newerKnown)
                {
                    continue;
                }

                if (!succeededByTarget.TryGetValue(targetId, out var lookup))
                {
                    lookup = await workflowCollection.ReadAsync(
                            $"deploy-target:{targetId}",
                            token => _workflowStore.GetMostRecentSucceededDeployByTargetAsync(targetId, token),
                            cancellationToken)
                        .ConfigureAwait(false);
                    succeededByTarget[targetId] = lookup;
                }

                // Unknown supersession is not "not superseded": an unread index yields no finding.
                if (!lookup.Succeeded
                    || (lookup.Value is { } succeeded && IsLaterDeployOfTarget(succeeded, operation, targetId)))
                {
                    continue;
                }

                var later = await workflowCollection.ReadAsync(
                        $"deploy-target:{targetId}:later-than:{operation.OperationId}",
                        token => _workflowStore.HasLaterDeployOfTargetAsync(operation, token),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!later.Succeeded || later.Value is null)
                {
                    // Legacy records have no creation-index coverage. Do not offer a rollback based
                    // on incomplete history, and publish partial source coverage for this pass.
                    if (later.Succeeded)
                    {
                        workflowCollection.ExpectUncollected($"deploy-target:{targetId}:creation-history");
                    }
                    continue;
                }

                if (later.Value.Value)
                {
                    continue;
                }
            }

            var deploy = operation.Deploy;
            var subject = new OpsFindingSubject
            {
                OperationId = operation.OperationId,
                TargetId = deploy?.TargetId,
            };
            var evidence = new List<string>
            {
                $"operation:{operation.OperationId}",
                $"GET /api/v1/admin/deploy/operations/{operation.OperationId}",
            };

            // A robustly-derivable rollback target is the revision the operation was moving away from
            // (Deploy.CurrentRevision). When it is unknown we cannot craft a safe payload, so the
            // finding is informational.
            var canRollback = deploy is not null && !string.IsNullOrWhiteSpace(deploy.CurrentRevision);
            OpsFindingRecommendedAction? action = null;
            if (canRollback)
            {
                var rollbackPayload = new DeployExecutionPayload
                {
                    TargetId = deploy!.TargetId,
                    DesiredRevision = deploy.CurrentRevision!,
                    CurrentRevision = deploy.DesiredRevision,
                    Rollback = true,
                }.Serialize();

                action = new OpsFindingRecommendedAction
                {
                    Kind = OperationClass.Deploy,
                    Summary = $"Roll back deploy target '{deploy.TargetId}' to revision '{deploy.CurrentRevision}'.",
                    ExecutionPayload = rollbackPayload,
                    Reason = $"Deploy operation {operation.OperationId} requires manual intervention; roll back to the prior revision.",
                };
            }

            var explanation = canRollback
                ? $"Deploy operation '{operation.OperationId}' for target '{deploy!.TargetId}' is stuck in ManualInterventionRequired. A rollback to the prior revision '{deploy.CurrentRevision}' is proposable through the approval gateway."
                : $"Deploy operation '{operation.OperationId}' is stuck in ManualInterventionRequired, but no rollback action is offered: the prior (rollback-target) revision is not recorded on the operation, so a safe rollback payload cannot be derived. Investigate and remediate manually.";

            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleDeployManualIntervention, subject),
                Rule = RuleDeployManualIntervention,
                Severity = OpsFindingSeverity.Critical,
                Title = "Deploy operation requires manual intervention",
                Explanation = explanation,
                DetectedAt = now,
                Subject = subject,
                EvidenceRefs = evidence,
                RecommendedAction = action,
            });
        }
    }

    // Parked deploys are read by kind and status, because the active index files them as terminal and never returns them.
    private async Task<List<WorkflowOperationRecord>?> ReadManualInterventionDeploysAsync(
        OpsFindingsStoreCollection workflowCollection,
        CancellationToken cancellationToken)
    {
        var collected = new List<WorkflowOperationRecord>();
        var sawTruncatedWindow = false;
        for (var page = 1; page <= ManualInterventionMaxPages; page++)
        {
            var query = new WorkflowOperationQuery
            {
                Kind = WorkflowOperationKind.Deploy,
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                Page = page,
                PageSize = ManualInterventionPageSize,
            };
            var read = await workflowCollection.ReadAsync(
                    page == 1 ? ManualInterventionComponentId : $"{ManualInterventionComponentId}:page-{page}",
                    token => _workflowStore!.QueryAsync(query, token),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!read.Succeeded)
            {
                return null;
            }

            // A store that ignores the query filters must not widen the rule's scope, and paging over a
            // set that moves under the reader can repeat an operation.
            collected.AddRange((read.Value?.Items ?? []).Where(IsStuckDeploy));
            sawTruncatedWindow |= read.Value?.IsTruncated == true;

            if (sawTruncatedWindow && read.Value is not { HasMore: true })
            {
                workflowCollection.ExpectUncollected($"{ManualInterventionComponentId}:beyond-materialization-window");
            }

            if (read.Value is not { HasMore: true })
            {
                return Deduplicate(collected);
            }
        }

        workflowCollection.ExpectUncollected($"{ManualInterventionComponentId}:beyond-page-{ManualInterventionMaxPages}");
        return Deduplicate(collected);
    }

    private static bool IsStuckDeploy(WorkflowOperationRecord operation)
        => operation is { Kind: WorkflowOperationKind.Deploy, Status: WorkflowOperationStatus.ManualInterventionRequired };

    private static List<WorkflowOperationRecord> Deduplicate(IEnumerable<WorkflowOperationRecord> operations)
        => operations.DistinctBy(operation => operation.OperationId, StringComparer.Ordinal).ToList();

    private static bool IsLaterDeployOfTarget(WorkflowOperationRecord candidate, WorkflowOperationRecord stuck, string targetId)
        => candidate.Kind == WorkflowOperationKind.Deploy
            && !string.Equals(candidate.OperationId, stuck.OperationId, StringComparison.Ordinal)
            && string.Equals(candidate.Deploy?.TargetId, targetId, StringComparison.Ordinal)
            && candidate.CreatedAt > stuck.CreatedAt;

    // Rule (g): per-protocol serving-latency/error-rate SLO breach, evidenced from the persisted
    // ops-health rollup history rather than the live in-process window. Informational: a protocol-wide
    // breach has no single safe automatic remediation. Fails open when the rollup store is unavailable.
    private async Task<bool> EvaluateServingLatencySloAsync(DateTimeOffset now, OpsFindingsOptions options, List<OpsFinding> findings, CancellationToken cancellationToken)
    {
        if (_rollupStore is null)
        {
            return false;
        }

        IReadOnlyList<OpsHealthLatencyRow> rows;
        try
        {
            var from = now - ServingLatencyBreachDetector.ReadWindow(options);
            rows = await _rollupStore.ReadLatencyAsync(OpsHealthRollupTier.OneMinute, from, now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }

        findings.AddRange(ServingLatencyBreachDetector.SustainedBreaches(rows, options)
            .Select(point => ServingLatencyBreachDetector.ToFinding(point, options, now)));
        return false;
    }

    // Compose revisions come from live executor readback. Other backends retain the
    // terminal-deploy index until their own live revision readback is available.
    private async Task EvaluatePlatformReleaseRuntimeDivergenceAsync(
        DateTimeOffset now,
        List<OpsFinding> findings,
        OpsFindingsStoreCollection? workflowCollection,
        IReadOnlyList<OpsManagedTargetHealthView> managedTargets,
        CancellationToken cancellationToken)
    {
        var controlPlane = _controlPlaneOptions.CurrentValue;
        var release = controlPlane.PlatformRelease.ToDefinition();
        if (release is null || !release.DeclaresServing) return;
        var declaredArtifact = release.ServingArtifactReference!;

        foreach (var target in controlPlane.DeployTargets)
        {
            var compose = target.TargetKind == DeployTargetKind.LocalCompose;
            if (string.IsNullOrWhiteSpace(target.TargetId)) continue;
            if (!string.IsNullOrWhiteSpace(target.ArtifactReference)
                && (!compose || !string.Equals(target.ArtifactReference, declaredArtifact, StringComparison.Ordinal)))
                continue;

            string? lastAppliedRevision;
            OpsManagedTargetHealthView? live = null;
            if (compose)
            {
                live = managedTargets.SingleOrDefault(item => item.TargetId == target.TargetId);
                if (live is not { Available: true, Status: "Healthy", RunningImage: not null, ServerVersion: not null })
                    continue;
                lastAppliedRevision = live.RunningImage;
            }
            else
            {
                if (_workflowStore is null || workflowCollection is null) continue;
                var lookup = await workflowCollection.ReadAsync(
                    $"deploy-target:{target.TargetId}",
                    token => _workflowStore.GetMostRecentSucceededDeployByTargetAsync(target.TargetId, token),
                    cancellationToken).ConfigureAwait(false);
                if (!lookup.Succeeded) continue;
                lastAppliedRevision = lookup.Value?.Deploy?.DesiredRevision;
            }

            if (string.Equals(lastAppliedRevision, declaredArtifact, StringComparison.Ordinal)) continue;
            var subject = new OpsFindingSubject { TargetId = target.TargetId, ReleaseVersion = release.Version };
            var evidence = compose
                ? new List<string> { ManagedComposeReleaseEvidence, $"compose-target:{target.TargetId}", $"running-image:{lastAppliedRevision}" }
                : new List<string>
                {
                    "GET /api/v1/admin/deploy/preflight?includeDiagnostics=true",
                    lastAppliedRevision is null ? $"terminal-index:{target.TargetId}:none" : $"terminal-index:{target.TargetId}:{lastAppliedRevision}"
                };
            var payload = new DeployExecutionPayload
            {
                TargetId = target.TargetId,
                DesiredRevision = declaredArtifact,
                CurrentRevision = lastAppliedRevision
            }.Serialize();
            var description = compose
                ? $"its live serving revision is '{lastAppliedRevision}'"
                : lastAppliedRevision is null
                    ? "no terminal-succeeded deploy operation is recorded for this target, so it is treated as divergent"
                    : $"its last-applied revision is '{lastAppliedRevision}'";
            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RulePlatformReleaseRuntimeDivergence, subject)
                    + (live?.ServingIncarnation is { } incarnation ? ":" + incarnation : string.Empty),
                Rule = RulePlatformReleaseRuntimeDivergence,
                Severity = OpsFindingSeverity.Warning,
                Title = "Deploy target has not converged to the declared platform release",
                Explanation = $"Serving target '{target.TargetId}' has not converged: {description}, which diverges from declared platform release '{release.Version}' ('{declaredArtifact}'). Convergence uses the existing approved Deploy operation and does not change workers.",
                DetectedAt = now,
                Subject = subject,
                EvidenceRefs = evidence,
                RecommendedAction = new OpsFindingRecommendedAction
                {
                    Kind = OperationClass.Deploy,
                    Summary = $"Deploy target '{target.TargetId}' to the declared platform release artifact '{declaredArtifact}'.",
                    ExecutionPayload = payload,
                    Reason = $"Target '{target.TargetId}' is divergent from declared platform release '{release.Version}'; converge to '{declaredArtifact}'."
                }
            });
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowService
{
    private const string RollbackSubmissionPendingPhase = "Rollback request accepted; submitting to deploy backend.";
    internal const string RollbackSubmissionRetryablePhase = "Rollback provider submission was not confirmed; retry is allowed.";
    private const string MaxStalenessParameterKey = "telemetry.max_staleness_seconds";
    private const string ErrorCountParameterKey = "telemetry.error_count.query";

    // These built-in providers query a fixed window and never read a sample's observation time, so they cannot honor a staleness limit.
    private static readonly HashSet<string> FixedWindowTelemetryProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "cloudwatch",
        "azuremonitor"
    };
    private static readonly Regex UnsafeOperationIdCharacters = new("[^a-z0-9]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly IDeployTargetRegistry _targetRegistry;
    private readonly IWorkflowOperationStore? _workflowStore;
    private readonly Dictionary<(string Backend, DeployTargetKind TargetKind), IDeployBackend> _backends;
    private readonly IOperatorApprovalEvaluator _approvalEvaluator;
    private readonly ILogger<DeployWorkflowService> _logger;
    private readonly IOptionsMonitor<ControlPlaneOptions>? _controlPlaneOptions;
    private readonly IOptions<Honua.Infrastructure.MultiTenancy.TenantContextOptions>? _tenantOptions;
    private readonly IOptions<RestoreCellOptions>? _restoreOptions;
    private readonly IOperationProposalStore? _proposalStore;
    private readonly OperationHumanApprovalAuthority? _humanApprovalAuthority;

    public DeployWorkflowService(
        IDeployTargetRegistry targetRegistry,
        IEnumerable<IWorkflowOperationStore> workflowStores,
        IEnumerable<IDeployBackend> backends,
        IOperatorApprovalEvaluator approvalEvaluator,
        ILogger<DeployWorkflowService> logger,
        IOptionsMonitor<ControlPlaneOptions>? controlPlaneOptions = null,
        IOptions<Honua.Infrastructure.MultiTenancy.TenantContextOptions>? tenantOptions = null,
        IOptions<RestoreCellOptions>? restoreOptions = null,
        IOperationProposalStore? proposalStore = null,
        OperationHumanApprovalAuthority? humanApprovalAuthority = null)
    {
        _controlPlaneOptions = controlPlaneOptions;
        _tenantOptions = tenantOptions;
        _restoreOptions = restoreOptions;
        _proposalStore = proposalStore;
        _humanApprovalAuthority = humanApprovalAuthority;
        _targetRegistry = targetRegistry;
        _workflowStore = workflowStores.FirstOrDefault();
        _backends = backends.ToDictionary(
            backend => (backend.BackendName, backend.TargetKind),
            backend => backend,
            EqualityComparer<(string Backend, DeployTargetKind TargetKind)>.Default);
        _approvalEvaluator = approvalEvaluator;
        _logger = logger;
    }

    public bool HasDurableStore => _workflowStore != null;

    internal async Task RecordInstalledRevisionAsync(string targetId, string revision, WorkflowOperationRecord convergence, CancellationToken cancellationToken)
    {
        EnsureDurableStoreConfigured();
        var id = "compose-baseline-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(targetId)));
        var existing = await _workflowStore!.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Kind != WorkflowOperationKind.Deploy || existing.Status != WorkflowOperationStatus.Succeeded ||
                !string.Equals(existing.Deploy?.TargetId, targetId, StringComparison.Ordinal))
                throw new InvalidOperationException("The installed Compose baseline is inconsistent.");
            return;
        }
        var target = await _targetRegistry.GetAsync(targetId, cancellationToken).ConfigureAwait(false);
        if (target?.TargetKind != DeployTargetKind.LocalCompose || !ComposeExecutorRules.IsImmutableImage(revision))
            throw new InvalidOperationException("The installed Compose revision could not be recorded.");
        var observedAt = DateTimeOffset.UtcNow;
        var baseline = new WorkflowOperationRecord
        {
            OperationId = id,
            Kind = WorkflowOperationKind.Deploy,
            Status = WorkflowOperationStatus.Succeeded,
            CreatedAt = convergence.CreatedAt.AddMilliseconds(-1),
            UpdatedAt = observedAt,
            CompletedAt = observedAt,
            CurrentPhase = "Verified installed revision before the first managed convergence.",
            Deploy = BuildSpec(target, revision, revision, null) with { ArtifactReference = revision, RequiresApproval = false },
            Audit = convergence.Audit with { Reason = "Installed serving revision baseline." }
        };
        if (!await _workflowStore.TryCreateAsync(baseline, TimeSpan.FromDays(365), cancellationToken).ConfigureAwait(false) &&
            await _workflowStore.GetAsync(id, cancellationToken).ConfigureAwait(false) is null)
            throw new InvalidOperationException("The installed Compose revision could not be retained.");
    }

    private bool RestoreAdmissionEnabled =>
        (_restoreOptions?.Value is { } options && (!string.IsNullOrWhiteSpace(options.CellPrefix) || options.Revisions.Count != 0)) ||
        _controlPlaneOptions?.CurrentValue.DeployTargets.Any(target => target.TargetKind == DeployTargetKind.LocalCompose) == true;

    public async Task<DeployWorkflowPlanResult?> PlanAsync(
        string targetId,
        string desiredRevision,
        string? currentRevision,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var target = await _targetRegistry.GetAsync(targetId, cancellationToken).ConfigureAwait(false);
        if (target == null)
        {
            return null;
        }

        var spec = BuildSpec(target, desiredRevision, currentRevision, parameterOverrides);
        var backend = ResolveBackend(target);
        var capabilities = backend == null
            ? null
            : await backend.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);

        // Bridge canonical approval evaluator with static RequiresApproval flag.
        // OR-combine: approval is required if either source says so.
        ApprovalRequirement? canonicalApproval = null;
        var requiresApproval = spec.RequiresApproval;
        if (principal != null)
        {
            canonicalApproval = _approvalEvaluator.Evaluate(principal, new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.Deployment,
                Operation = OperatorOperation.Publish
            });
            var combinedApproval = spec.RequiresApproval || canonicalApproval.IsRequired;
            OperatorAuthorizationLog.DeployApprovalBridged(
                _logger, spec.RequiresApproval, canonicalApproval.IsRequired, combinedApproval);
            requiresApproval = combinedApproval;
        }

        var plan = backend == null
            ? new DeployPlan
            {
                IsReadyToSubmit = false,
                RequiresApproval = requiresApproval,
                RequiresOutOfBandMigrations = spec.RequiresOutOfBandMigrations,
                BlockingReasons =
                [
                    $"No deploy backend is registered for target '{target.TargetId}' ({target.Backend})."
                ],
                Warnings = Array.Empty<string>()
            }
            : await backend.PlanAsync(spec, cancellationToken).ConfigureAwait(false);

        // If the backend returned its own plan, override RequiresApproval with the bridged value
        // and recompute IsReadyToSubmit — backends derive it from spec.RequiresApproval which
        // does not yet include the canonical evaluator's decision.
        if (backend != null && requiresApproval != plan.RequiresApproval)
        {
            plan = plan with
            {
                RequiresApproval = requiresApproval,
                IsReadyToSubmit = plan.IsReadyToSubmit && !requiresApproval
            };
        }

        // A configured-but-malformed progressive canary ramp must block submission rather than
        // silently falling back to single-step promotion. The reconciler ignores invalid ramps,
        // so surface the misconfiguration to the operator at plan time.
        if (spec.CanaryRamp is { IsValid: false } invalidRamp)
        {
            var rampBlock = DescribeInvalidCanaryRamp(invalidRamp);
            plan = plan with
            {
                IsReadyToSubmit = false,
                BlockingReasons = [.. plan.BlockingReasons, rampBlock]
            };
        }

        // Validate the telemetry and promotion gates before any mutation: an invalid,
        // silently-ignored or unresolvable gate configuration blocks submission here instead of
        // being discovered by the reconciler after the candidate is already receiving traffic.
        foreach (var gateBlock in new[] { DescribeTelemetryGateBlock(spec), DeployPromotionPolicy.Validate(spec) }.OfType<string>())
        {
            plan = plan with
            {
                IsReadyToSubmit = false,
                BlockingReasons = [.. plan.BlockingReasons, gateBlock]
            };
        }

        plan = await ApplyProbeUrlValidationAsync(
                plan,
                spec,
                _controlPlaneOptions?.CurrentValue.AllowPrivateNetworkProbes == true,
                cancellationToken)
            .ConfigureAwait(false);
        plan = ApplyTargetIdentityOverrideBlock(plan, target, parameterOverrides);

        return new DeployWorkflowPlanResult(target, spec, plan, capabilities, canonicalApproval);
    }

    // A probe URL the runtime would refuse is refused at plan time; an unresolvable host is only a warning because that failure is transient.
    private static async Task<DeployPlan> ApplyProbeUrlValidationAsync(
        DeployPlan plan,
        DeployOperationSpec spec,
        bool allowPrivateNetworkProbes,
        CancellationToken cancellationToken)
    {
        var (blocks, warnings) = await DescribeProbeUrlFindingsAsync(spec, allowPrivateNetworkProbes, cancellationToken)
            .ConfigureAwait(false);
        if (blocks.Count == 0 && warnings.Count == 0)
        {
            return plan;
        }

        return plan with
        {
            IsReadyToSubmit = plan.IsReadyToSubmit && blocks.Count == 0,
            BlockingReasons = [.. plan.BlockingReasons, .. blocks],
            Warnings = [.. plan.Warnings, .. warnings]
        };
    }

    private static async Task<(List<string> Blocks, List<string> Warnings)> DescribeProbeUrlFindingsAsync(
        DeployOperationSpec spec,
        bool allowPrivateNetworkProbes,
        CancellationToken cancellationToken)
    {
        var blocks = new List<string>();
        var warnings = new List<string>();
        var policy = DeployTelemetryPolicy.Parse(spec);
        if (policy is not { IsValid: true })
        {
            return (blocks, warnings);
        }

        foreach (var (key, url) in new[]
                 {
                     ("telemetry.healthz.url", policy.HealthProbeUrl),
                     ("telemetry.golden_query.url", policy.GoldenQueryUrl)
                 })
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var validation = await DeployProbeUrlPolicy
                .ValidateAsync(url, allowPrivateNetworkProbes, cancellationToken)
                .ConfigureAwait(false);
            if (validation.IsValid)
            {
                continue;
            }

            if (validation.IsHostResolutionUnavailable)
            {
                warnings.Add($"{key} {validation.ErrorMessage} The probe re-checks it on every cycle.");
                continue;
            }

            blocks.Add(
                $"Telemetry gate configuration rejected: {key} {validation.ErrorMessage} " +
                "Deploy probes only reach public HTTPS endpoints, so this gate could never be evaluated.");
        }

        return (blocks, warnings);
    }

    private string? DescribeTelemetryGateBlock(DeployOperationSpec spec)
    {
        var policy = DeployTelemetryPolicy.Parse(spec);
        if (policy == null)
        {
            return null;
        }

        if (!policy.IsValid)
        {
            return $"Telemetry gate configuration rejected: {policy.ValidationError}";
        }

        if (policy.IsHealthOnly || _controlPlaneOptions == null)
        {
            return null;
        }

        var connection = _controlPlaneOptions.CurrentValue.TelemetryConnections.FirstOrDefault(candidate =>
            string.Equals(candidate.ConnectionId, policy.ConnectionId, StringComparison.Ordinal));
        if (connection == null)
        {
            return $"Telemetry gate configuration rejected: connection '{policy.ConnectionId}' is not configured under " +
                "ControlPlane:TelemetryConnections, so the metric gate could never be satisfied.";
        }

        // CloudWatch and Azure Monitor query a fixed 300-second window and never read a sample's observation
        // time, so an explicit staleness bound on them would be silently ignored.
        if (spec.Parameters.TryGetValue(MaxStalenessParameterKey, out var staleness) &&
            !string.IsNullOrWhiteSpace(staleness) &&
            FixedWindowTelemetryProviders.Contains(connection.Provider?.Trim() ?? string.Empty))
        {
            return $"Telemetry gate configuration rejected: {MaxStalenessParameterKey} is not honored by connection " +
                $"'{connection.ConnectionId}': its '{connection.Provider}' provider reads a fixed 300-second query window, " +
                "so the bound would be silently ignored.";
        }

        // Only the fixed-window cloud providers read an error-count numerator and report a series that
        // matched nothing. Elsewhere the numerator would never be read and the gate
        // would hold until the evidence grace expired; Prometheus expresses the same intent with
        // "or vector(0)" in telemetry.error_rate.query, as the built-in presets do.
        if (!string.IsNullOrWhiteSpace(policy.ErrorCountQuery) &&
            !FixedWindowTelemetryProviders.Contains(connection.Provider?.Trim() ?? string.Empty))
        {
            return $"Telemetry gate configuration rejected: {ErrorCountParameterKey} is not supported by connection " +
                $"'{connection.ConnectionId}': its '{connection.Provider}' provider does not read an error-count numerator. " +
                "Use telemetry.error_rate.query (for Prometheus, add \"or vector(0)\" to the error series).";
        }

        return null;
    }

    // The exposure stamp records the first moment the candidate served traffic, and an existing stamp is never moved.
    internal static DateTimeOffset? StampTrafficExposure(DateTimeOffset? existing, WorkflowOperationStatus status)
        => existing ?? (status is WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.Succeeded
            ? DateTimeOffset.UtcNow
            : null);

    public async Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();
        return await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowOperationPage> ListDeployOperationsAsync(
        WorkflowOperationStatus? status,
        WorkflowOperationKind? kind,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();
        return await _workflowStore!.QueryAsync(
                new WorkflowOperationQuery
                {
                    Kind = kind,
                    Status = status,
                    Page = page,
                    PageSize = pageSize
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<WorkflowOperationRecord?> GetMostRecentSucceededDeployAsync(
        string targetId,
        CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();
        return await _workflowStore!.GetMostRecentSucceededDeployByTargetAsync(targetId, cancellationToken).ConfigureAwait(false);
    }

    public Task<WorkflowOperationRecord?> CreateAsync(
        string targetId,
        string desiredRevision,
        string? currentRevision,
        string? requestedBy,
        string? reason,
        string? idempotencyKey,
        string? correlationId,
        OperationPriority priority,
        bool submitImmediately,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
        => CreateWithBackupAsync(targetId, desiredRevision, currentRevision, requestedBy, reason,
            idempotencyKey, correlationId, priority, submitImmediately, parameterOverrides, principal,
            preMigrationBackupId: null, restoreOwnerId: null, approval: null, cancellationToken);

    internal async Task<WorkflowOperationRecord?> CreateWithBackupAsync(
        string targetId,
        string desiredRevision,
        string? currentRevision,
        string? requestedBy,
        string? reason,
        string? idempotencyKey,
        string? correlationId,
        OperationPriority priority,
        bool submitImmediately,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        ClaimsPrincipal? principal,
        string? preMigrationBackupId,
        string? restoreOwnerId,
        DeployApproval? approval,
        CancellationToken cancellationToken)
    {
        EnsureDurableStoreConfigured();
        await using var admission = RestoreAdmissionEnabled
            ? await RestoreDeployAdmission.AcquireAsync(_workflowStore!, CreateOperationId(idempotencyKey), restoreOwnerId, false, cancellationToken, _logger).ConfigureAwait(false)
            : null;
        if (admission is not null) cancellationToken = admission.Token;

        var planningResult = await PlanAsync(
                targetId,
                desiredRevision,
                currentRevision,
                parameterOverrides,
                principal,
                cancellationToken)
            .ConfigureAwait(false);

        if (planningResult == null)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var operationId = CreateOperationId(idempotencyKey);
        var requestFingerprint = CreateRequestFingerprint(
            targetId,
            planningResult.Target.Backend,
            planningResult.Target.TargetKind,
            desiredRevision,
            currentRevision,
            priority,
            submitImmediately,
            parameterOverrides,
            preMigrationBackupId);

        var operation = new WorkflowOperationRecord
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.Deploy,
            // A crash during provider submission must leave an active durable record so
            // restore admission cannot mistake an in-flight deployment for a safe cell.
            Status = submitImmediately && planningResult.Plan.IsReadyToSubmit
                ? WorkflowOperationStatus.Submitted : DeterminePersistedStatus(planningResult.Plan),
            Priority = priority,
            CreatedAt = now,
            SubmittedAt = submitImmediately && planningResult.Plan.IsReadyToSubmit ? now : null,
            UpdatedAt = now,
            CurrentPhase = DeterminePersistedPhase(planningResult.Plan, submitImmediately),
            ErrorMessage = planningResult.Plan.BlockingReasons.Count > 0
                ? string.Join(" ", planningResult.Plan.BlockingReasons)
                : null,
            Warnings = planningResult.Plan.Warnings,
            BlockingReasons = planningResult.Plan.BlockingReasons,
            Audit = new OperationAuditInfo
            {
                RequestedBy = requestedBy,
                RequestedByActorId = Honua.Infrastructure.Security.CanonicalSecurityActor.Resolve(principal) is { IsDurablyRevalidatable: true } actor
                    ? actor.ActorId : null,
                ApprovedBy = planningResult.Target.TargetKind == DeployTargetKind.LocalCompose ? approval?.ApprovedBy : null,
                ProposalId = approval?.ProposalId,
                // The tenant binding is captured from the validated identity here,
                // so the protection window sealed at activation can bind recovery to the same pair.
                TenantId = Honua.Server.Features.Admin.PlatformDeployAuthority.ResolveTenantId(principal, _tenantOptions?.Value),
                Reason = reason,
                IdempotencyKey = idempotencyKey,
                CorrelationId = correlationId,
                RequestFingerprint = requestFingerprint,
                ApprovalPolicyRef = planningResult.CanonicalApproval?.PolicyRef,
                ApprovalReasonCodes = planningResult.CanonicalApproval?.ReasonCodes ?? []
            },
            Concurrency = new OperationConcurrencyPolicy
            {
                PartitionKey = $"{planningResult.Target.Environment}:{planningResult.Target.TargetId}",
                RequiresExclusiveLease = true
            },
            Deploy = planningResult.Spec with { PreMigrationBackupId = preMigrationBackupId }
        };

        var immediateBackend = submitImmediately && planningResult.Plan.IsReadyToSubmit
            ? ResolveBackend(planningResult.Target) : null;
        if (immediateBackend is ICheckpointedDeployBackend checkpointedBackend && checkpointedBackend.RequiresCheckpoint(operation))
        {
            // Persist the checkpoint before releasing admission; the reconciler owns the next step.
            operation = operation with { CurrentPhase = ICheckpointedDeployBackend.PendingPhase };
        }

        var priorOperation = await _workflowStore!.GetAsync(operation.OperationId, cancellationToken).ConfigureAwait(false);
        if (priorOperation != null)
        {
            EnsureMatchingIdempotentRequest(priorOperation, requestFingerprint);
            return priorOperation;
        }

        await using var submissionLease = submitImmediately && planningResult.Plan.IsReadyToSubmit
            ? await RestoreDeployAdmission.AcquireWorkflowAsync(_workflowStore!, operation.OperationId, cancellationToken).ConfigureAwait(false)
            : null;
        if (submissionLease is not null) cancellationToken = submissionLease.Token;
        var created = await _workflowStore!.TryCreateAsync(operation, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!created)
        {
            var existing = await _workflowStore.GetAsync(operation.OperationId, cancellationToken).ConfigureAwait(false);
            if (existing != null)
            {
                EnsureMatchingIdempotentRequest(existing, requestFingerprint);
                return existing;
            }

            throw new InvalidOperationException("Failed to durably record the deploy operation before backend submission.");
        }

        if (submitImmediately && planningResult.Plan.IsReadyToSubmit)
        {
            var backend = immediateBackend;
            if (operation.CurrentPhase == ICheckpointedDeployBackend.PendingPhase)
            {
                return operation;
            }

            if (backend != null)
            {
                var submitted = operation;
                try
                {
                    if (await PrepareSubmissionAsync(operation, backend, cancellationToken).ConfigureAwait(false) is not { } prepared)
                    {
                        return await _workflowStore.GetAsync(operation.OperationId, cancellationToken).ConfigureAwait(false);
                    }

                    operation = prepared;
                    submitted = prepared;
                    var submission = await backend.StartAsync(operation, cancellationToken).ConfigureAwait(false);
                    operation = operation with
                    {
                        Status = submission.Status,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        ProviderOperationId = submission.ProviderOperationId,
                        CurrentPhase = submission.Message ?? "Submitted to deploy backend",
                        ErrorMessage = submission.Detail,
                        Deploy = operation.Deploy! with
                        {
                            CurrentRevision = PriorRevision(operation, submission),
                            TrafficExposedAt = StampTrafficExposure(operation.Deploy.TrafficExposedAt, submission.Status)
                        }
                    };
                }
                catch (DeployAdmissionBlockedException ex)
                {
                    operation = AdmissionRefused(
                        operation with { Status = DeterminePersistedStatus(planningResult.Plan) }, ex);
                }
                catch (DeployProviderTransientException ex) when (backend is IResumableDeployBackend resumable &&
                    resumable.CanResumeSubmission(operation))
                {
                    operation = DeferTransientSubmission(operation, ex);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                // Intentional broad catch: this is a per-backend deploy-submission attempt; any
                // failure from the external backend call is recorded as a Failed workflow status
                // rather than propagated, so the durable operation record always reflects the outcome.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.DeploySubmissionFailed(_logger, operation.OperationId, targetId, ex);
                    operation = operation with
                    {
                        Status = WorkflowOperationStatus.Failed,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        CompletedAt = DateTimeOffset.UtcNow,
                        CurrentPhase = "Backend submission failed.",
                        ErrorMessage = $"Backend submission failed ({ex.GetType().Name})."
                    };
                }

                return await SaveSubmissionAsync(submitted, operation, cancellationToken).ConfigureAwait(false);
            }
        }

        return operation;
    }

    public Task<WorkflowOperationRecord?> SubmitAsync(
        string operationId,
        string? requestedBy,
        string? reason,
        CancellationToken cancellationToken = default)
        => SubmitCoreAsync(new DeploySubmission(operationId, requestedBy, reason, null), null, cancellationToken);

    private sealed record DeploySubmission(string OperationId, string? ActorId, string? Reason, string? RestoreOwnerId);

    private async Task<WorkflowOperationRecord?> SubmitCoreAsync(
        DeploySubmission submission, OperationProposal? approvedProposal, CancellationToken cancellationToken)
    {
        var (operationId, requestedBy, reason, restoreOwnerId) = submission;
        EnsureDurableStoreConfigured();
        await using var admission = RestoreAdmissionEnabled
            ? await RestoreDeployAdmission.AcquireAsync(_workflowStore!, operationId, restoreOwnerId, false, cancellationToken, _logger).ConfigureAwait(false)
            : null;
        if (admission is not null) cancellationToken = admission.Token;

        var operation = await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (operation == null)
        {
            return null;
        }

        if (operation.Kind != WorkflowOperationKind.Deploy || operation.Deploy == null)
        {
            throw new ResourceConflictException("Only deploy workflow operations can be submitted.");
        }

        await using var submissionLease = RequiresSubmissionLease(operation)
            ? await RestoreDeployAdmission.AcquireWorkflowAsync(_workflowStore!, operationId, cancellationToken).ConfigureAwait(false)
            : null;
        if (submissionLease is not null)
        {
            cancellationToken = submissionLease.Token;
            operation = await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (operation?.Kind != WorkflowOperationKind.Deploy || operation.Deploy is null)
                throw new ResourceConflictException("Deploy operation changed while acquiring its submission lease.");
        }

        if (operation.Status is WorkflowOperationStatus.Submitted
            or WorkflowOperationStatus.Reconciling
            or WorkflowOperationStatus.RollbackRequested
            or WorkflowOperationStatus.Succeeded
            or WorkflowOperationStatus.RolledBack
            or WorkflowOperationStatus.ManualInterventionRequired
            or WorkflowOperationStatus.Failed)
        {
            return operation;
        }

        DeployHumanApproval? manualApproval = null;
        if (approvedProposal is null && (operation.Deploy.RequiresApproval
            || operation.Deploy.TargetKind == DeployTargetKind.LocalCompose
            || operation.Status == WorkflowOperationStatus.AwaitingApproval))
        {
            manualApproval = await VerifyManualApprovalAsync(operation, "submit", requestedBy, cancellationToken).ConfigureAwait(false);
            requestedBy = manualApproval.ActorId;
        }

        if (operation.BlockingReasons.Count > 0)
        {
            throw new ResourceConflictException(
                $"Deploy operation '{operation.OperationId}' cannot be submitted: {string.Join(" ", operation.BlockingReasons)}");
        }

        // The persisted blocking reasons describe the connections as they were at plan time. A reload or
        // restart can remove a connection or change its provider before submission, so check the gate again
        // against the current configuration before anything is claimed or mutated.
        if (DescribeTelemetryGateBlock(operation.Deploy) is { } gateBlock)
        {
            throw new ResourceConflictException(
                $"Deploy operation '{operation.OperationId}' cannot be submitted: {gateBlock}");
        }

        // A probe host can resolve differently at submit time than it did at plan time (for example
        // after an approval wait), so the probe destination rule is re-applied before any mutation.
        var (probeBlocks, _) = await DescribeProbeUrlFindingsAsync(
                operation.Deploy,
                _controlPlaneOptions?.CurrentValue.AllowPrivateNetworkProbes == true,
                cancellationToken)
            .ConfigureAwait(false);
        if (probeBlocks.Count > 0)
        {
            throw new ResourceConflictException(
                $"Deploy operation '{operation.OperationId}' cannot be submitted: {string.Join(" ", probeBlocks)}");
        }

        var target = await _targetRegistry.GetAsync(operation.Deploy.TargetId, cancellationToken).ConfigureAwait(false);
        var backend = target == null ? null : ResolveBackend(target);
        if (backend == null)
        {
            throw new ResourceConflictException(
                $"No deploy backend is registered for target '{operation.Deploy.TargetId}' ({operation.Deploy.Backend}).");
        }

        var audit = MergeSubmissionAudit(operation.Audit, requestedBy, reason) with
        {
            DeployHumanApproval = manualApproval ?? operation.Audit.DeployHumanApproval,
            ProposalId = approvedProposal?.ProposalId ?? operation.Audit.ProposalId,
        };
        if (approvedProposal is not null || operation.Deploy.RequiresApproval || operation.Status == WorkflowOperationStatus.AwaitingApproval)
            audit = audit with { ApprovedBy = requestedBy };
        if (operation.Deploy.TargetKind == DeployTargetKind.LocalCompose)
        {
            if (string.IsNullOrWhiteSpace(requestedBy) ||
                (approvedProposal is null && (operation.Audit.RequestedByActorId is null
                    || IsSameActor(operation.Audit.RequestedByActorId, requestedBy))))
            {
                throw new ResourceConflictException(
                    "Separation of duties: a different identified principal must submit this Compose operation; older plans must be recreated.");
            }

            audit = audit with { ApprovedBy = requestedBy };
        }

        // Atomically claim the operation before calling the backend. Transitions Planned -> Submitted
        // via CAS (version check): only one concurrent SubmitAsync wins; the loser re-reads the
        // current state, which is already Submitted/Reconciling/etc., and returns it directly without
        // triggering a second backend deployment (BH5-021).
        var preliminary = operation with
        {
            Status = WorkflowOperationStatus.Submitted,
            SubmittedAt = operation.SubmittedAt ?? DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = backend is ICheckpointedDeployBackend checkpointed && checkpointed.RequiresCheckpoint(operation)
                ? ICheckpointedDeployBackend.PendingPhase
                : SubmittingPhase,
            Audit = audit
        };

        var claimed = await _workflowStore!.TrySetAsync(preliminary, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!claimed)
        {
            // Another concurrent SubmitAsync already claimed this operation. Re-read and return
            // the current state so the caller sees the latest status without executing twice.
            return await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        }

        if (preliminary.CurrentPhase == ICheckpointedDeployBackend.PendingPhase)
        {
            return await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            if (await PrepareSubmissionAsync(preliminary, backend, cancellationToken).ConfigureAwait(false) is not { } prepared)
            {
                return await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            }

            preliminary = prepared;
            var backendSubmission = await backend.StartAsync(preliminary, cancellationToken).ConfigureAwait(false);
            var updated = preliminary with
            {
                Status = backendSubmission.Status,
                UpdatedAt = DateTimeOffset.UtcNow,
                ProviderOperationId = backendSubmission.ProviderOperationId,
                CurrentPhase = backendSubmission.Message ?? "Submitted to deploy backend",
                ErrorMessage = backendSubmission.Detail,
                Deploy = operation.Deploy with
                {
                    CurrentRevision = PriorRevision(preliminary, backendSubmission),
                    TrafficExposedAt = StampTrafficExposure(operation.Deploy.TrafficExposedAt, backendSubmission.Status)
                }
            };

            return await SaveSubmissionAsync(preliminary, updated, cancellationToken).ConfigureAwait(false);
        }
        catch (DeployAdmissionBlockedException ex)
        {
            var refused = AdmissionRefused(preliminary with { Status = operation.Status }, ex);
            return await SaveSubmissionAsync(preliminary, refused, cancellationToken).ConfigureAwait(false);
        }
        catch (DeployProviderTransientException ex) when (backend is IResumableDeployBackend resumable &&
            resumable.CanResumeSubmission(preliminary))
        {
            var deferred = DeferTransientSubmission(preliminary, ex);
            return await SaveSubmissionAsync(preliminary, deferred, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional broad catch: this is a per-backend deploy-submission attempt; any failure
        // from the external backend call is recorded as a Failed workflow status rather than
        // propagated, so the durable operation record always reflects the outcome.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DeploySubmissionFailed(_logger, operation.OperationId, operation.Deploy.TargetId, ex);
            var failed = preliminary with
            {
                Status = WorkflowOperationStatus.Failed,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Backend submission failed.",
                ErrorMessage = $"Backend submission failed ({ex.GetType().Name})."
            };

            return await SaveSubmissionAsync(preliminary, failed, cancellationToken).ConfigureAwait(false);
        }
    }

    private static WorkflowOperationRecord DeferTransientSubmission(
        WorkflowOperationRecord operation, DeployProviderTransientException failure)
        => DeployWorkflowReconciler.WithTransientDeferral(operation, DateTimeOffset.UtcNow, failure.Message) with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null
        };

    private static WorkflowOperationRecord AdmissionRefused(
        WorkflowOperationRecord operation, DeployAdmissionBlockedException refusal)
        => operation with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null,
            CurrentPhase = "Deployment admission refused; submit again after the deployment alarms recover.",
            ErrorMessage = refusal.Message
        };

    internal enum DeployPromotionOutcome
    {
        NotFound,

        PreconditionFailed,

        Promoted
    }

    internal sealed record DeployPromotionResult(
        DeployPromotionOutcome Outcome,
        WorkflowOperationRecord? Operation,
        string? PreconditionDetail);

    public async Task<DeployPromotionResult> PromoteAsync(
        string operationId,
        string? requestedBy,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();
        await using var admission = RestoreAdmissionEnabled
            ? await RestoreDeployAdmission.AcquireAsync(_workflowStore!, operationId, null, true, cancellationToken, _logger).ConfigureAwait(false)
            : null;
        if (admission is not null) cancellationToken = admission.Token;

        await using var promotionLease = await RestoreDeployAdmission.AcquireWorkflowAsync(
            _workflowStore!, operationId, cancellationToken).ConfigureAwait(false);
        cancellationToken = promotionLease.Token;

        var operation = await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (operation == null)
        {
            return new DeployPromotionResult(DeployPromotionOutcome.NotFound, null, null);
        }

        if (operation.Kind != WorkflowOperationKind.Deploy || operation.Deploy == null)
        {
            return new DeployPromotionResult(
                DeployPromotionOutcome.PreconditionFailed,
                operation,
                "Only deploy workflow operations can be promoted.");
        }

        var preconditionDetail = DescribePromotionPrecondition(operation);
        if (preconditionDetail != null)
        {
            return new DeployPromotionResult(DeployPromotionOutcome.PreconditionFailed, operation, preconditionDetail);
        }

        var approval = await VerifyManualApprovalAsync(operation, "promote", requestedBy, cancellationToken).ConfigureAwait(false);
        requestedBy = approval.ActorId;
        operation = operation with { Audit = operation.Audit with { DeployHumanApproval = approval } };

        var target = await _targetRegistry.GetAsync(operation.Deploy.TargetId, cancellationToken).ConfigureAwait(false);
        var backend = target == null ? null : ResolveBackend(target);
        if (backend == null)
        {
            var updatedNoBackend = operation with
            {
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Manual promotion requested but no backend is registered for this target.",
                ErrorMessage = "Manual promotion is not possible because no deploy backend is registered for this target.",
                Audit = MergePromotionAudit(operation.Audit, requestedBy, reason)
            };

            await _workflowStore.SetAsync(updatedNoBackend, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new DeployPromotionResult(DeployPromotionOutcome.Promoted, updatedNoBackend, null);
        }

        if (backend is ICheckpointedDeployBackend checkpointed && checkpointed.RequiresCheckpoint(operation) &&
            operation.Deploy.TrafficExposedAt is null)
        {
            if (!IsCheckpointReadyForManualCutover(operation))
            {
                return new DeployPromotionResult(DeployPromotionOutcome.PreconditionFailed, operation,
                    "Checkpoint preparation and activation must finish before manual cutover.");
            }

            if (await DescribeCutoverBlockerAsync(operation, backend, cancellationToken).ConfigureAwait(false) is { } blocker)
            {
                return new DeployPromotionResult(DeployPromotionOutcome.PreconditionFailed, operation, blocker);
            }

            var authorized = operation with
            {
                Status = WorkflowOperationStatus.Submitted,
                CurrentPhase = ICheckpointedDeployBackend.CutoverPhase,
                UpdatedAt = DateTimeOffset.UtcNow,
                Audit = MergePromotionAudit(operation.Audit, requestedBy, reason)
            };
            if (!await _workflowStore.TrySetAsync(authorized, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                throw new ResourceConflictException("Deploy operation changed while cutover was being authorized.");
            }

            var saved = await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            return new DeployPromotionResult(DeployPromotionOutcome.Promoted, saved, null);
        }

        var phaseBeforePromotion = operation.CurrentPhase;
        var pending = operation with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Manual promotion submitted; awaiting provider observation.",
            Audit = MergePromotionAudit(operation.Audit, requestedBy, reason),
            Deploy = operation.Deploy with { ManualPromotionPending = true }
        };
        if (!await _workflowStore.TrySetAsync(pending, cancellationToken: cancellationToken).ConfigureAwait(false))
            throw new ResourceConflictException("Deploy operation changed while promotion was being authorized.");
        operation = pending with { Version = operation.Version + 1 };

        DeployObservation observation;
        try
        {
            observation = await backend.PromoteAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DeployAdmissionBlockedException or DeployProviderTransientException)
        {
            var cleared = WithRefusedPromotion(operation, phaseBeforePromotion, ex);
            await _workflowStore.TrySetAsync(cleared, cancellationToken: cancellationToken).ConfigureAwait(false);
            var latest = await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false) ?? cleared;
            return new DeployPromotionResult(DeployPromotionOutcome.PreconditionFailed, latest, ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional broad catch: this is a manual promotion attempt against the deploy backend; any
        // failure is recorded as ManualInterventionRequired rather than propagated, so the durable
        // operation record and audit trail always reflect the outcome for the operator to act on.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DeployManualPromotionFailed(_logger, operation.OperationId, operation.Deploy.TargetId, ex);
            var failed = operation with
            {
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Manual promotion failed at the deploy backend.",
                ErrorMessage = $"Manual promotion failed ({ex.GetType().Name}).",
                Audit = operation.Audit
            };

            await _workflowStore.TrySetAsync(failed, cancellationToken: cancellationToken).ConfigureAwait(false);
            var savedFailure = await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            return new DeployPromotionResult(DeployPromotionOutcome.Promoted, savedFailure, null);
        }

        var now = DateTimeOffset.UtcNow;
        var updated = operation with
        {
            Status = observation.Status,
            UpdatedAt = now,
            CompletedAt = observation.Status is WorkflowOperationStatus.Succeeded
                or WorkflowOperationStatus.Failed
                or WorkflowOperationStatus.RolledBack
                or WorkflowOperationStatus.ManualInterventionRequired
                ? now
                : null,
            ProviderOperationId = observation.ProviderOperationId ?? operation.ProviderOperationId,
            CurrentPhase = observation.Message ?? "Manual promotion requested.",
            ObservedState = observation.ObservedRevision ?? operation.ObservedState,
            ErrorMessage = observation.Status == WorkflowOperationStatus.Failed
                ? observation.Message ?? operation.ErrorMessage
                : null,
            Deploy = operation.Deploy with
            {
                CurrentRevision = string.IsNullOrWhiteSpace(operation.Deploy.CurrentRevision)
                    ? observation.ObservedRevision ?? operation.Deploy.CurrentRevision
                    : operation.Deploy.CurrentRevision,
                TrafficExposedAt = operation.Deploy.TrafficExposedAt,
                ManualPromotionPending = false
            },
            Audit = operation.Audit
        };

        // A manual promote bypasses the reconcile loop (it drives the backend
        // directly, above), so it must open the same post-activation observation window the reconciler
        // opens for an automatic promotion — otherwise a forced cutover would skip straight to a
        // terminal Succeeded with no recovery window at all.
        updated = DeployWorkflowReconciler.BeginPostActivationObservationIfPromoted(updated);

        await _workflowStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false);
        updated = await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false) ?? updated;
        Log.DeployManuallyPromoted(
            _logger,
            operation.OperationId,
            operation.Deploy.TargetId,
            requestedBy ?? "(unattributed)",
            updated.Status.ToString());

        return new DeployPromotionResult(DeployPromotionOutcome.Promoted, updated, null);
    }

    // Promotion is valid only while the rollout is in flight and has not already activated a candidate.
    internal static bool IsCheckpointReadyForManualCutover(WorkflowOperationRecord operation)
        => !string.IsNullOrWhiteSpace(operation.ProviderOperationId) &&
           !string.IsNullOrWhiteSpace(operation.Deploy?.CurrentRevision) &&
           operation.CurrentPhase is not (ICheckpointedDeployBackend.PendingPhase or
               ICheckpointedDeployBackend.PreparingPhase or ICheckpointedDeployBackend.PreparedPhase or
               ICheckpointedDeployBackend.CutoverPhase);

    private static string? DescribePromotionPrecondition(WorkflowOperationRecord operation)
        => operation.Deploy?.ManualPromotionPending == true
            ? "The previous manual promotion must be observed before another promotion can be requested."
            : operation.Status switch
            {
                WorkflowOperationStatus.Reconciling when operation.Deploy?.Protection != null =>
                    "The deploy operation has already been promoted.",
                WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling => null,
                WorkflowOperationStatus.Planned or WorkflowOperationStatus.AwaitingApproval =>
                    "The deploy operation must be submitted before it can be promoted.",
                WorkflowOperationStatus.RollbackRequested =>
                    "The deploy operation is rolling back and cannot be promoted.",
                WorkflowOperationStatus.Succeeded =>
                    "The deploy operation has already been promoted.",
                WorkflowOperationStatus.RolledBack or WorkflowOperationStatus.Failed
                    or WorkflowOperationStatus.ManualInterventionRequired =>
                    $"The deploy operation is already in a terminal state ({operation.Status}) and cannot be promoted.",
                _ => $"The deploy operation cannot be promoted from status {operation.Status}."
            };

    private static OperationAuditInfo MergePromotionAudit(OperationAuditInfo audit, string? requestedBy, string? reason)
        => audit with
        {
            RequestedBy = audit.RequestedBy ?? requestedBy,
            ApprovedBy = requestedBy,
            Reason = string.IsNullOrWhiteSpace(reason)
                ? audit.Reason
                : string.IsNullOrWhiteSpace(audit.Reason)
                    ? reason
                    : $"{audit.Reason} | promote: {reason}"
        };

    public async Task<WorkflowOperationRecord?> RequestRollbackAsync(
        string operationId,
        string? requestedBy,
        string? reason,
        bool? approvedMetadataReleaseIsDataAffecting = null,
        bool? approvedMetadataReleaseRequiresApproval = null,
        CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();
        await using var admission = RestoreAdmissionEnabled
            ? await RestoreDeployAdmission.AcquireAsync(_workflowStore!, operationId, null, false, cancellationToken, _logger).ConfigureAwait(false)
            : null;
        if (admission is not null) cancellationToken = admission.Token;

        var operation = await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (operation == null)
        {
            return null;
        }

        if (operation.Kind == WorkflowOperationKind.MetadataRelease)
        {
            EnsureMetadataReleaseRollbackApprovalStillMatches(
                operation,
                approvedMetadataReleaseIsDataAffecting,
                approvedMetadataReleaseRequiresApproval);
            return await RequestMetadataReleaseRollbackAsync(operation, requestedBy, reason, cancellationToken)
                .ConfigureAwait(false);
        }

        if (operation.Kind != WorkflowOperationKind.Deploy || operation.Deploy == null)
        {
            throw new ResourceConflictException("Rollback is only supported for deploy workflow operations.");
        }

        if (operation.Status == WorkflowOperationStatus.RollbackRequested &&
            !string.Equals(operation.CurrentPhase, RollbackSubmissionRetryablePhase, StringComparison.Ordinal))
        {
            return operation;
        }

        if (operation.Status is WorkflowOperationStatus.RolledBack
            or WorkflowOperationStatus.ManualInterventionRequired
            or WorkflowOperationStatus.Failed)
        {
            return operation;
        }

        WorkflowOperationRecord updated;
        if (operation.Status is WorkflowOperationStatus.Planned or WorkflowOperationStatus.AwaitingApproval)
        {
            updated = operation with
            {
                Status = WorkflowOperationStatus.RolledBack,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                CurrentPhase = WithdrawnBeforeSubmissionPhase,
                Audit = operation.Audit with
                {
                    RequestedBy = requestedBy ?? operation.Audit.RequestedBy,
                    Reason = reason ?? operation.Audit.Reason
                }
            };
        }
        else
        {
            var target = await _targetRegistry.GetAsync(operation.Deploy.TargetId, cancellationToken).ConfigureAwait(false);
            var backend = target == null ? null : ResolveBackend(target);
            if (backend == null)
            {
                updated = operation with
                {
                    Status = WorkflowOperationStatus.ManualInterventionRequired,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow,
                    CurrentPhase = "Rollback requested but no backend is registered for this target.",
                    ErrorMessage = "Manual rollback is required because no deploy backend is registered for this target.",
                    Audit = operation.Audit with
                    {
                        RequestedBy = requestedBy ?? operation.Audit.RequestedBy,
                        Reason = reason ?? operation.Audit.Reason
                    },
                    Deploy = DeployWorkflowReconciler.WithProtectionPhase(
                        operation.Deploy,
                        DeployProtectionPhase.Unavailable,
                        "rollback-backend-unavailable")
                };
            }
            else
            {
                // Claim rollback intent before mutating the provider. The CAS is the serialization
                // point shared with reconciliation: once accepted, a stale forward observation can
                // no longer erase the rollback, and duplicate callers cannot invoke the provider.
                var rollbackClaim = operation with
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    CompletedAt = null,
                    CurrentPhase = RollbackSubmissionPendingPhase,
                    ErrorMessage = null,
                    Deploy = DeployWorkflowReconciler.WithoutRollbackAttempts(operation.Deploy),
                    Audit = operation.Audit with
                    {
                        RequestedBy = requestedBy ?? operation.Audit.RequestedBy,
                        Reason = reason ?? operation.Audit.Reason
                    }
                };

                if (!await _workflowStore.TrySetAsync(rollbackClaim, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    return await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
                }

                // TrySetAsync increments the durable version. Carry that token into the provider-result
                // CAS without an extra read; another writer, if any, will make this CAS lose safely.
                rollbackClaim = rollbackClaim with { Version = operation.Version + 1 };
                DeployObservation observation;
                try
                {
                    observation = await backend.RollbackAsync(rollbackClaim, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    await MarkRollbackSubmissionRetryableAsync(
                            rollbackClaim,
                            $"Rollback provider submission was not confirmed ({ex.GetType().Name}).")
                        .ConfigureAwait(false);
                    throw;
                }
                if (!IsRollbackConfirmed(observation))
                {
                    await MarkRollbackSubmissionRetryableAsync(
                            rollbackClaim,
                            observation.Message ?? $"Rollback backend returned unexpected status '{observation.Status}'.")
                        .ConfigureAwait(false);
                    return await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
                }

                updated = BuildConfirmedRollbackRecord(rollbackClaim, observation, operation.ProviderOperationId);

                if (!await _workflowStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    return await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
                }

                return updated;
            }
        }

        if (await _workflowStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return updated;
        }

        return await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsRollbackConfirmed(DeployObservation observation)
        => !observation.IsTransientFailure &&
            observation.Status is WorkflowOperationStatus.RollbackRequested
                or WorkflowOperationStatus.RolledBack
                or WorkflowOperationStatus.Failed
                or WorkflowOperationStatus.ManualInterventionRequired;

    // The recorded attempt makes the reconciler re-drive the provider rollback on its bounded budget.
    private static DeployOperationSpec PendingRollbackRetry(DeployOperationSpec deploy)
        => DeployWorkflowReconciler.WithProtectionPhase(
            DeployWorkflowReconciler.WithRollbackAttempts(deploy, 1),
            DeployProtectionPhase.Recovering,
            "rollback-retry-pending");

    private static WorkflowOperationRecord BuildConfirmedRollbackRecord(
        WorkflowOperationRecord rollbackClaim,
        DeployObservation observation,
        string? priorProviderOperationId)
    {
        // An out-of-band rollback bypasses the reconciler's own rollback signaling, so it keeps
        // Deploy.Protection consistent with the settled or pending rollback outcome.
        var rollbackDeploySpec = observation.Status == WorkflowOperationStatus.RolledBack
            ? DeployWorkflowReconciler.WithoutProtection(rollbackClaim.Deploy!)
            : DeployWorkflowReconciler.WithProtectionPhase(
                rollbackClaim.Deploy!,
                observation.Status is WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired
                    ? DeployProtectionPhase.Unavailable
                    : DeployProtectionPhase.Recovering,
                "rollback-requested-out-of-band");

        return rollbackClaim with
        {
            Status = observation.Status,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = observation.Status is WorkflowOperationStatus.RolledBack
                or WorkflowOperationStatus.Failed
                or WorkflowOperationStatus.ManualInterventionRequired
                ? DateTimeOffset.UtcNow
                : null,
            ProviderOperationId = observation.ProviderOperationId ?? priorProviderOperationId,
            CurrentPhase = observation.Message ?? "Rollback requested",
            ErrorMessage = observation.Status == WorkflowOperationStatus.Failed ? observation.Message : null,
            Deploy = rollbackDeploySpec
        };
    }

    private async Task MarkRollbackSubmissionRetryableAsync(
        WorkflowOperationRecord rollbackClaim,
        string reason)
    {
        var workflowStore = _workflowStore;
        if (workflowStore == null)
        {
            return;
        }

        var current = rollbackClaim;
        while (current.Status == WorkflowOperationStatus.RollbackRequested &&
               !string.Equals(current.CurrentPhase, RollbackSubmissionRetryablePhase, StringComparison.Ordinal))
        {
            var retryable = current with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentPhase = RollbackSubmissionRetryablePhase,
                ErrorMessage = reason,
                Deploy = PendingRollbackRetry(current.Deploy!)
            };

            if (await workflowStore.TrySetAsync(retryable, cancellationToken: CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }

            var persisted = await workflowStore.GetAsync(current.OperationId, CancellationToken.None).ConfigureAwait(false);
            if (persisted == null)
            {
                return;
            }

            current = persisted;
        }
    }

    private async Task<WorkflowOperationRecord> RequestMetadataReleaseRollbackAsync(
        WorkflowOperationRecord operation,
        string? requestedBy,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (operation.MetadataRelease == null)
        {
            throw new ResourceConflictException("Metadata release rollback requires metadata release context.");
        }

        if (operation.Status is WorkflowOperationStatus.RollbackRequested or WorkflowOperationStatus.RolledBack)
        {
            return operation;
        }

        var now = DateTimeOffset.UtcNow;
        var rollbackPlan = operation.MetadataRelease.RollbackPlan;
        var updatedMetadataRelease = operation.MetadataRelease with
        {
            CurrentStage = MetadataReleaseStage.RollbackRequested
        };
        var updated = operation with
        {
            Status = WorkflowOperationStatus.RollbackRequested,
            UpdatedAt = now,
            CompletedAt = null,
            CurrentPhase = rollbackPlan == null
                ? "Metadata release rollback requested; rollback class was not precomputed."
                : $"Metadata release rollback requested using {rollbackPlan.Class} plan.",
            ErrorMessage = null,
            MetadataRelease = updatedMetadataRelease,
            Audit = operation.Audit with
            {
                RequestedBy = requestedBy ?? operation.Audit.RequestedBy,
                Reason = reason ?? operation.Audit.Reason
            }
        };

        Log.MetadataReleaseRollbackRequested(
            _logger,
            operation.OperationId,
            operation.MetadataRelease.PackageId,
            rollbackPlan?.Class.ToString() ?? "Unspecified",
            rollbackPlan?.IsDataAffecting ?? true);

        await _workflowStore!.SetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private static void EnsureMetadataReleaseRollbackApprovalStillMatches(
        WorkflowOperationRecord operation,
        bool? approvedIsDataAffecting,
        bool? approvedRequiresApproval)
    {
        if (!approvedIsDataAffecting.HasValue && !approvedRequiresApproval.HasValue)
        {
            return;
        }

        var currentPlan = operation.MetadataRelease?.RollbackPlan;
        var currentIsDataAffecting = currentPlan?.IsDataAffecting ?? true;
        var currentRequiresApproval = currentIsDataAffecting || currentPlan?.RequiresExplicitApproval == true;
        if ((!approvedIsDataAffecting.HasValue || currentIsDataAffecting == approvedIsDataAffecting.Value) &&
            (!approvedRequiresApproval.HasValue || currentRequiresApproval == approvedRequiresApproval.Value))
        {
            return;
        }

        throw new ResourceConflictException(
            "Metadata release rollback plan changed before rollback could be requested. Re-read the operation and retry approval.");
    }

    private static WorkflowOperationStatus DeterminePersistedStatus(DeployPlan plan)
    {
        if (plan.RequiresApproval)
        {
            return WorkflowOperationStatus.AwaitingApproval;
        }

        return WorkflowOperationStatus.Planned;
    }

    private static string DeterminePersistedPhase(DeployPlan plan, bool submitImmediately)
    {
        if (plan.RequiresApproval)
        {
            return "Awaiting approval before backend submission.";
        }

        if (submitImmediately && plan.IsReadyToSubmit)
        {
            return SubmittingPhase;
        }

        if (plan.BlockingReasons.Count > 0)
        {
            return "Blocked pending operator action.";
        }

        return "Planned and ready for submission.";
    }

    private static bool IsSameActor(string requestedByActorId, string submitterActorId)
    {
        if (string.Equals(requestedByActorId, submitterActorId, StringComparison.Ordinal))
        {
            return true;
        }

        var requestedKey = Honua.Infrastructure.Security.CanonicalSecurityActor.ResolveIdentityKey(requestedByActorId);
        var submitterKey = Honua.Infrastructure.Security.CanonicalSecurityActor.ResolveIdentityKey(submitterActorId);
        return requestedKey is not null && string.Equals(requestedKey, submitterKey, StringComparison.Ordinal);
    }

    internal static string CreateOperationId(string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return $"deploy-{Guid.NewGuid():N}";
        }

        var normalizedKey = idempotencyKey.Trim();
        var slug = UnsafeOperationIdCharacters
            .Replace(normalizedKey.ToLowerInvariant(), "-")
            .Trim('-');

        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "key";
        }

        if (slug.Length > 48)
        {
            slug = slug[..48].Trim('-');
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedKey));
        var hash = Convert.ToHexString(hashBytes.AsSpan(0, 6)).ToLowerInvariant();
        return $"deploy-{slug}-{hash}";
    }

    private static string CreateRequestFingerprint(
        string targetId,
        string backend,
        DeployTargetKind targetKind,
        string desiredRevision,
        string? currentRevision,
        OperationPriority priority,
        bool submitImmediately,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        string? preMigrationBackupId)
    {
        var normalizedParameters = parameterOverrides == null
            ? Array.Empty<DeployRequestFingerprintParameter>()
            : parameterOverrides
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new DeployRequestFingerprintParameter
                {
                    Key = pair.Key,
                    Value = pair.Value
                })
                .ToArray();

        var payload = JsonSerializer.Serialize(
            new DeployRequestFingerprintPayload
            {
                TargetId = targetId.Trim(),
                // Backend + TargetKind participate in the fingerprint: two targets
                // may share a TargetId string but route to different backends (e.g.
                // kubernetes vs. cloud-run). Excluding them lets a replay for one
                // backend be accepted as idempotent for another.
                Backend = backend?.Trim(),
                TargetKind = targetKind.ToString(),
                DesiredRevision = desiredRevision.Trim(),
                CurrentRevision = currentRevision?.Trim(),
                Priority = priority.ToString(),
                SubmitImmediately = submitImmediately,
                PreMigrationBackupId = preMigrationBackupId,
                Parameters = normalizedParameters
            },
            DeployControlJsonContext.Default.DeployRequestFingerprintPayload);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static void EnsureMatchingIdempotentRequest(WorkflowOperationRecord existing, string requestFingerprint)
    {
        var existingFingerprint = existing.Audit.RequestFingerprint;
        if (!string.IsNullOrWhiteSpace(existingFingerprint) &&
            string.Equals(existingFingerprint, requestFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        throw new ResourceConflictException(
            $"Idempotency key '{existing.Audit.IdempotencyKey}' is already associated with a different deploy request.");
    }

    private static OperationAuditInfo MergeSubmissionAudit(OperationAuditInfo audit, string? requestedBy, string? reason)
        => audit with
        {
            RequestedBy = audit.RequestedBy ?? requestedBy,
            Reason = string.IsNullOrWhiteSpace(reason)
                ? audit.Reason
                : string.IsNullOrWhiteSpace(audit.Reason)
                    ? reason
                    : $"{audit.Reason} | submit: {reason}"
        };

    private static partial class Log
    {
        [LoggerMessage(9100, LogLevel.Information, "Metadata release rollback requested for operation {OperationId}, package {PackageId}, class {RollbackClass}, data affecting {IsDataAffecting}")]
        public static partial void MetadataReleaseRollbackRequested(
            ILogger logger,
            string operationId,
            string packageId,
            string rollbackClass,
            bool isDataAffecting);

        [LoggerMessage(9101, LogLevel.Error, "Deploy backend submission failed for operation {OperationId}, target {TargetId}")]
        public static partial void DeploySubmissionFailed(
            ILogger logger,
            string operationId,
            string targetId,
            Exception exception);

        [LoggerMessage(9102, LogLevel.Information, "Deploy operation {OperationId} (target {TargetId}) manually promoted by {RequestedBy}; backend status {Status}")]
        public static partial void DeployManuallyPromoted(
            ILogger logger,
            string operationId,
            string targetId,
            string requestedBy,
            string status);

        [LoggerMessage(9103, LogLevel.Error, "Manual promotion failed for deploy operation {OperationId}, target {TargetId}")]
        public static partial void DeployManualPromotionFailed(
            ILogger logger,
            string operationId,
            string targetId,
            Exception exception);
    }

    private static DeployOperationSpec BuildSpec(
        DeployTargetDefinition target,
        string desiredRevision,
        string? currentRevision,
        IReadOnlyDictionary<string, string>? parameterOverrides)
    {
        var mergedParameters = new Dictionary<string, string>(target.Parameters, StringComparer.Ordinal);
        if (parameterOverrides != null)
        {
            foreach (var (key, value) in parameterOverrides)
            {
                mergedParameters[key] = value;
            }
        }

        var canaryRamp = ParseCanaryRamp(mergedParameters);
        if (canaryRamp is { IsValid: true })
        {
            // Pin the first ramp step's weight onto the spec parameters so the initial backend
            // submission serves the configured starting canary share. Subsequent steps are
            // advanced by the reconciler. Single-step deploys (no ramp) are untouched.
            var initialWeight = canaryRamp.StepWeights[0];
            mergedParameters["deployment.canary_weight_percentage"] =
                initialWeight.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var resolvedCurrentRevision = currentRevision;
        if (string.IsNullOrWhiteSpace(resolvedCurrentRevision))
        {
            if (mergedParameters.TryGetValue("deployment.current_revision", out var deploymentCurrentRevision) &&
                !string.IsNullOrWhiteSpace(deploymentCurrentRevision))
            {
                resolvedCurrentRevision = deploymentCurrentRevision;
            }
            else if (mergedParameters.TryGetValue("lambda.current_version", out var lambdaCurrentVersion) &&
                     !string.IsNullOrWhiteSpace(lambdaCurrentVersion))
            {
                resolvedCurrentRevision = lambdaCurrentVersion;
            }
            else if (mergedParameters.TryGetValue("aws.lambda.alias_current_version", out var awsLambdaCurrentVersion) &&
                     !string.IsNullOrWhiteSpace(awsLambdaCurrentVersion))
            {
                resolvedCurrentRevision = awsLambdaCurrentVersion;
            }
        }

        return new DeployOperationSpec
        {
            TargetId = target.TargetId,
            TargetKind = target.TargetKind,
            Backend = target.Backend,
            Environment = target.Environment,
            TargetName = target.TargetName,
            ArtifactReference = target.ArtifactReference,
            RuntimeProfile = target.RuntimeProfile,
            CurrentRevision = resolvedCurrentRevision,
            DesiredRevision = desiredRevision,
            RequiresOutOfBandMigrations = target.RequiresOutOfBandMigrations,
            RequiresApproval = target.RequiresApproval,
            Parameters = mergedParameters,
            CanaryRamp = canaryRamp
        };
    }

    // An invalid canary ramp fails validation instead of being discarded, and absent ramp parameters keep the single-step bake.
    private static CanaryRampSpec? ParseCanaryRamp(Dictionary<string, string> parameters)
    {
        if (!parameters.TryGetValue("deployment.canary_ramp.step_weights", out var rawWeights) ||
            string.IsNullOrWhiteSpace(rawWeights))
        {
            return null;
        }

        var stepWeights = new List<int>();
        foreach (var token in rawWeights.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var weight))
            {
                stepWeights.Add(weight);
            }
            else
            {
                // Preserve an out-of-range marker so IsValid fails deterministically.
                stepWeights.Add(-1);
            }
        }

        var bakeSeconds = parameters.TryGetValue("deployment.canary_ramp.step_bake_seconds", out var rawBake) &&
            double.TryParse(rawBake, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedBake) &&
            parsedBake > 0
                ? TimeSpan.FromSeconds(parsedBake)
                : TimeSpan.FromMinutes(2);

        return new CanaryRampSpec
        {
            StepWeights = stepWeights,
            StepBakeDuration = bakeSeconds
        };
    }

    private static string DescribeInvalidCanaryRamp(CanaryRampSpec ramp)
    {
        if (ramp.StepWeights.Count == 0)
        {
            return "Progressive canary ramp is invalid: deployment.canary_ramp.step_weights must list at least one weight.";
        }

        if (ramp.StepBakeDuration <= TimeSpan.Zero)
        {
            return "Progressive canary ramp is invalid: deployment.canary_ramp.step_bake_seconds must be greater than zero.";
        }

        if (ramp.StepWeights[^1] != 100)
        {
            return "Progressive canary ramp is invalid: the final deployment.canary_ramp.step_weights value must be 100.";
        }

        return "Progressive canary ramp is invalid: deployment.canary_ramp.step_weights must be strictly increasing whole percentages between 1 and 100.";
    }

    private IDeployBackend? ResolveBackend(DeployTargetDefinition target)
        => _backends.GetValueOrDefault((target.Backend, target.TargetKind));

    private void EnsureDurableStoreConfigured()
    {
        if (_workflowStore == null)
        {
            throw new InvalidOperationException("Deploy workflow operations require PostgreSQL-backed durable storage.");
        }
    }
}

internal sealed record DeployRequestFingerprintPayload
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PreMigrationBackupId { get; init; }

    public required string TargetId { get; init; }
    public string? Backend { get; init; }
    public string? TargetKind { get; init; }
    public required string DesiredRevision { get; init; }
    public string? CurrentRevision { get; init; }
    public required string Priority { get; init; }
    public required bool SubmitImmediately { get; init; }
    public required DeployRequestFingerprintParameter[] Parameters { get; init; }
}

internal sealed record DeployRequestFingerprintParameter
{
    public required string Key { get; init; }
    public required string Value { get; init; }
}

internal sealed record DeployWorkflowPlanResult(
    DeployTargetDefinition Target,
    DeployOperationSpec Spec,
    DeployPlan Plan,
    DeployBackendCapabilities? Capabilities,
    ApprovalRequirement? CanonicalApproval = null);

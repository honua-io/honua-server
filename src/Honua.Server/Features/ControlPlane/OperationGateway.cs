// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Exceptions;
using Honua.Alerts.Ops;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Honua.Core.Features.MultiTenancy.Abstractions;
using ICanonicalOperationInvoker = Honua.Core.Features.Operations.Abstractions.IOperationInvoker;
using IOperationEnvelopeFactory = Honua.Core.Features.Operations.Abstractions.IOperationEnvelopeFactory;
using IOperationInstanceStore = Honua.Core.Features.Operations.Abstractions.IOperationInstanceStore;
using IOperationApprovalRequestMapper = Honua.Core.Features.Operations.Abstractions.IOperationApprovalRequestMapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane;

internal sealed partial class OperationGateway : IOperationGateway, IOpsRemediationGateway
{
    private static readonly TimeSpan CompletionPersistenceTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] DefaultManagedAdminRoles = ["admin", "administrator"];
    private readonly IGuardrailLadder _ladder;
    private readonly IOperationProposalStore _proposalStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IProposalNotifier _notifier;
    private readonly ILogger<OperationGateway> _logger;
    private readonly IOperationProposalEvidenceValidator? _evidenceValidator;
    private readonly OperationProposerApiKeyAuthority? _proposerKeyAuthority;
    private readonly IOperationHumanApprovalVerifier? _humanApprovalVerifier;
    private readonly OperationInitiationResolver? _initiationResolver;

    public OperationGateway(
        IGuardrailLadder ladder,
        IOperationProposalStore proposalStore,
        IServiceScopeFactory scopeFactory,
        IProposalNotifier notifier,
        ILogger<OperationGateway> logger,
        IOperationProposalEvidenceValidator? evidenceValidator = null,
        OperationProposerApiKeyAuthority? proposerKeyAuthority = null,
        IOperationHumanApprovalVerifier? humanApprovalVerifier = null,
        OperationInitiationResolver? initiationResolver = null)
    {
        _ladder = ladder;
        _proposalStore = proposalStore;
        _scopeFactory = scopeFactory;
        _notifier = notifier;
        _logger = logger;
        _evidenceValidator = evidenceValidator;
        _proposerKeyAuthority = proposerKeyAuthority;
        _humanApprovalVerifier = humanApprovalVerifier;
        _initiationResolver = initiationResolver;
    }

    private enum InvocationOrigin
    {
        Caller,
        BackgroundRemediation,
    }

    public Task<OperationGatewayResult> RouteRemediationAsync(
        OperationGatewayRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var scope = _scopeFactory.CreateScope();
        var httpContext = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
        // HTTP callers cannot acquire background authority, even through accidental reuse
        // of this internal entry point. The ordinary route resolves their authenticated actor.
        if (httpContext is not null)
        {
            return RouteAsync(request, cancellationToken);
        }

        // This identity is assigned by the server call boundary, never recognized from a
        // request value. Existing proposal/envelope records retain it through audit/replay.
        return RouteCoreAsync(request with
        {
            RequestedBy = "service:ops-findings",
            RequestedByAgent = null,
        }, InvocationOrigin.BackgroundRemediation, cancellationToken);
    }

    public Task<OperationGatewayResult> RouteAsync(
        OperationGatewayRequest request,
        CancellationToken cancellationToken = default)
        => RouteCoreAsync(request, InvocationOrigin.Caller, cancellationToken);

    private async Task<OperationGatewayResult> RouteCoreAsync(
        OperationGatewayRequest request,
        InvocationOrigin origin,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = ResolveRequestIdentity(request);
        var actionDiscriminator = request.ActionDiscriminator
            ?? (request.Kind == OperationClass.AdminConfigChange
                ? TryReadActionDiscriminator(request.ExecutionPayload)
                : null);
        var canonicalRequest = request with { ActionDiscriminator = actionDiscriminator };
        if (canonicalRequest.AutonomyContext is not null)
        {
            return await RouteAutonomyCompatibilityAsync(
                    canonicalRequest,
                    origin,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var invoker = scope.ServiceProvider.GetRequiredService<ICanonicalOperationInvoker>();
        var handle = await invoker.SubmitAsync(
                new OperationRequest
                {
                    OperationId = LegacyOperationIds.For(request.Kind),
                    GatewayRequest = canonicalRequest,
                    DryRun = request.Plan?.DryRun.Count > 0,
                },
                new OperationPolicyContext
                {
                    OperationInstanceId = request.OperationInstanceId,
                    CorrelationId = request.CorrelationId,
                    TenantId = request.TenantId,
                    PrincipalId = request.RequestedBy ?? request.RequestedByAgent,
                    Roles = OperationProposalRoleAuthority.CombineRoles(
                        request.RequestedByRoles,
                        OperationProposalRoleAuthority.Classify(request.RequestedByAgent)),
                    AuthorizationOutcome = "gateway-authorized",
                    RootProvisioningOperationId = request.RootProvisioningOperationId,
                },
                cancellationToken)
            .ConfigureAwait(false);

        var tier = handle.PolicyDecision switch
        {
            PolicyDecisionKind.RequireApproval => GuardrailTier.RequiresApproval,
            PolicyDecisionKind.Deny => GuardrailTier.Blocked,
            _ => GuardrailTier.DirectExecute,
        };
        var decision = new GuardrailDecision(
            tier,
            request.Kind,
            HonuaEdition.Community,
            "canonical-operation-runtime");
        Log.OperationRouted(_logger, request.Kind.ToString(), tier.ToString(), decision.Source);

        return new OperationGatewayResult
        {
            Outcome = handle.Status switch
            {
                OperationHandleStatus.Completed or OperationHandleStatus.Queued or OperationHandleStatus.Running
                    => OperationGatewayOutcome.Executed,
                OperationHandleStatus.RequiresApproval => OperationGatewayOutcome.ProposalCreated,
                OperationHandleStatus.Denied or OperationHandleStatus.DryRunRequired
                    => OperationGatewayOutcome.Blocked,
                OperationHandleStatus.Indeterminate => OperationGatewayOutcome.Indeterminate,
                OperationHandleStatus.Failed when handle.Reason?.StartsWith(
                    "No executor is registered",
                    StringComparison.Ordinal) == true => OperationGatewayOutcome.NotSupported,
                _ => OperationGatewayOutcome.Failed,
            },
            Decision = decision,
            ProposalId = handle.ProposalId,
            AuditId = handle.AuditId,
            ExecutionOperationId = handle.JobId,
            Message = handle.Reason ?? handle.Result?.Summary,
        };
    }

    private async Task<OperationGatewayResult> RouteAutonomyCompatibilityAsync(
        OperationGatewayRequest request,
        InvocationOrigin origin,
        CancellationToken cancellationToken)
    {
        var actionDiscriminator = request.ActionDiscriminator;
        var decision = actionDiscriminator is null
            ? _ladder.Resolve(request.Kind)
            : _ladder.Resolve(request.Kind, actionDiscriminator);
        Log.OperationRouted(_logger, request.Kind.ToString(), decision.Tier.ToString(), decision.Source);

        if (origin == InvocationOrigin.BackgroundRemediation && decision.Tier == GuardrailTier.RequiresApproval && request.RequestedByAgent is null)
        {
            var autonomy = await EvaluateAutonomyAsync(
                    request,
                    decision,
                    actionDiscriminator,
                    cancellationToken)
                .ConfigureAwait(false);
            if (autonomy.ShouldAutoApply)
            {
                return await ExecuteAutonomousAsync(request, autonomy, cancellationToken).ConfigureAwait(false);
            }
        }

        return decision.Tier switch
        {
            GuardrailTier.Blocked => new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.Blocked,
                Decision = decision,
                Message = $"Operation '{request.Kind}' is not permitted at the {decision.Edition} edition.",
            },
            GuardrailTier.RequiresApproval => await CreateProposalAsync(request, decision, cancellationToken)
                .ConfigureAwait(false),
            _ => await ExecuteDirectAsync(request, decision, cancellationToken).ConfigureAwait(false),
        };
    }

    public async Task<OperationGatewayResult> CreateApprovalProposalAsync(
        string operationInstanceId,
        OperationGatewayRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationInstanceId);
        ArgumentNullException.ThrowIfNull(request);
        request = request with { OperationInstanceId = operationInstanceId };

        if (request.Plan is null)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var invoker = scope.ServiceProvider.GetRequiredService<ICanonicalOperationInvoker>();
            var validation = await invoker.ValidateAsync(
                    new OperationRequest
                    {
                        OperationId = request.OperationId ?? LegacyOperationIds.For(request.Kind),
                        GatewayRequest = request,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!validation.IsValid)
            {
                return new OperationGatewayResult
                {
                    Outcome = OperationGatewayOutcome.Failed,
                    Decision = _ladder.Resolve(request.Kind),
                    Message = validation.Messages.Count == 0
                        ? "Canonical operation validation failed."
                        : string.Join(" ", validation.Messages),
                };
            }

            request = request with { Plan = validation.ApprovalPlan };
        }

        // The approval requirement was already decided by an upstream domain gate
        // (e.g. the geoprocessing destructive-plan gate), so we do NOT re-run the
        // edition ladder — we only need the RequiresApproval floor. Resolve the class
        // decision to carry a truthful edition/source, then force the tier to
        // RequiresApproval so the proposal is always persisted for human resolution.
        var baseDecision = _ladder.Resolve(request.Kind);
        var decision = baseDecision.Tier == GuardrailTier.RequiresApproval
            ? baseDecision
            : new GuardrailDecision(
                GuardrailTier.RequiresApproval,
                request.Kind,
                baseDecision.Edition,
                "upstream-gate-requires-approval");

        Log.OperationRouted(_logger, request.Kind.ToString(), decision.Tier.ToString(), decision.Source);

        return await CreateProposalAsync(request, decision, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationProposal?> ApplyApprovedProposalAsync(
        string proposalId,
        OperationProposalApprovalContext approval,
        CancellationToken cancellationToken = default)
    {
        var approvedBy = approval.ApprovedBy;
        var proposal = await _proposalStore.GetAsync(proposalId, cancellationToken).ConfigureAwait(false);
        if (proposal == null)
        {
            return null;
        }

        if (proposal.Status != OperationProposalStatus.AwaitingApproval)
        {
            await ReconcileAutonomyProposalResolutionAsync(proposal, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Proposal '{proposalId}' is '{proposal.Status}' and cannot be approved.");
        }

        if (OperationProposalApprovalWindow.IsElapsed(proposal, DateTimeOffset.UtcNow))
        {
            throw new InvalidOperationException("The proposal approval window has expired. Create a new proposal.");
        }

        await PreCheckHumanApprovalAsync(proposal, approval, cancellationToken).ConfigureAwait(false);

        try
        {
            await ValidateCurrentProposerAsync(proposal.RequestedBy, cancellationToken).ConfigureAwait(false);
            await ValidateCurrentProposerPlatformAuthorityAsync(proposal, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not ServiceUnavailableException)
        {
            await OperationApprovalDenialRecorder.RecordAsync(
                _scopeFactory,
                new() { Subject = OperationApprovalDenialSubject.For(proposal), Actor = approvedBy, Reason = OperationApprovalDenialReason.CurrentAuthority, Decision = OperationApprovalDecision.Approve },
                cancellationToken)
                .ConfigureAwait(false);
            throw;
        }

        try
        {
            if (proposal.Evidence is not null)
            {
                if (_evidenceValidator is null)
                {
                    throw new InvalidOperationException(
                        "Evidence-bound proposals require the authenticated approval validation boundary.");
                }

                await _evidenceValidator.ValidateApprovalAsync(proposal, approval, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException ex) when (ex is not ServiceUnavailableException)
        {
            await OperationApprovalDenialRecorder.RecordAsync(
                _scopeFactory,
                new() { Subject = OperationApprovalDenialSubject.For(proposal), Actor = approvedBy, Reason = OperationApprovalDenialReason.EvidenceInvalid, Decision = OperationApprovalDecision.Approve },
                cancellationToken)
                .ConfigureAwait(false);
            throw;
        }

        // Atomically claim the proposal before invoking the executor.
        // Transitions AwaitingApproval → Executing via a CAS write: only one concurrent
        // caller wins this write; all others re-read a non-AwaitingApproval status and
        // throw, preventing double-execution of non-idempotent operations (BH4-031).
        proposal = await ClaimForExecutionAsync(proposal, approval, cancellationToken).ConfigureAwait(false);

        var request = RebuildRequest(proposal) with
        {
            ApprovedBy = approvedBy,
            ApprovedProposalId = proposal.ProposalId,
            IdempotencyKey = ApprovedExecutionKey.For(proposal),
        };
        string? executionOperationId = null;
        var status = OperationProposalStatus.Failed;
        string? failureMessage = null;
        var approvalAuditRecorded = false;
        var canonicalDispatchStarted = false;

        try
        {
            await RecordApprovalAsync(proposal, approvedBy, cancellationToken).ConfigureAwait(false);
            approvalAuditRecorded = true;
            await using var scope = _scopeFactory.CreateAsyncScope();
            var invoker = scope.ServiceProvider.GetRequiredService<ICanonicalOperationInvoker>();
            var operationId = proposal.OperationId ?? LegacyOperationIds.For(proposal.Kind);
            var mapper = scope.ServiceProvider
                .GetServices<IOperationApprovalRequestMapper>()
                .SingleOrDefault(candidate => string.Equals(candidate.OperationId, operationId, StringComparison.Ordinal));
            var replay = mapper?.MapReplay(request);
            var tenantContext = scope.ServiceProvider.GetService<RequestTenantContext>();
            var previousTenant = tenantContext?.TenantId;
            var previousTenantSource = tenantContext?.Source ?? TenantContextSource.Anonymous;
            var schemaContext = scope.ServiceProvider.GetService<SchemaContext>();
            var previousSchema = schemaContext?.CurrentSchema;
            var replayTenantId = replay is null ? proposal.TenantId : replay.TenantId;
            tenantContext?.Set(replayTenantId, TenantContextSource.Claim);
            if (schemaContext is not null)
            {
                schemaContext.CurrentSchema = replay?.SchemaName;
            }

            OperationHandle? handle = null;
            try
            {
                // Recheck after claim/scope/replay preparation, immediately before canonical dispatch.
                await ValidateCurrentProposerAsync(proposal.RequestedBy, cancellationToken).ConfigureAwait(false);
                await ValidateCurrentProposerPlatformAuthorityAsync(proposal, cancellationToken).ConfigureAwait(false);
                var (replayRoles, folderFailureDetail) = await ResolveFolderAndReplayRolesAsync(
                    proposal, scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
                if (folderFailureDetail is not null)
                {
                    failureMessage = folderFailureDetail;
                }
                else
                {
                    canonicalDispatchStarted = true;
                    handle = await invoker.SubmitAsync(
                        replay?.Request ?? new OperationRequest
                        {
                            OperationId = operationId,
                            GatewayRequest = request,
                        },
                        new OperationPolicyContext
                        {
                            OperationInstanceId = proposal.Audit.OperationInstanceId,
                            CorrelationId = proposal.Audit.CorrelationId,
                            PrincipalId = proposal.RequestedBy ?? proposal.RequestedByAgent,
                            Roles = replayRoles,
                            TenantId = replayTenantId,
                            SchemaName = replay?.SchemaName,
                            AuthorizationOutcome = "approved",
                            ApprovedProposalId = proposal.ProposalId,
                            ApprovedPlanHash = proposal.SealedPlanHash,
                            ScopeGoverned = proposal.ScopeGoverned,
                            RecognizedScopes = proposal.RecognizedScopes,
                            RootProvisioningOperationId = request.RootProvisioningOperationId,
                        },
                        cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                if (schemaContext is not null)
                {
                    schemaContext.CurrentSchema = previousSchema;
                }

                tenantContext?.Set(previousTenant, previousTenantSource);
            }
            if (handle is not null)
            {
                executionOperationId = handle.JobId;
                status = handle.Status switch
                {
                    OperationHandleStatus.Completed => OperationProposalStatus.Succeeded,
                    OperationHandleStatus.Queued or OperationHandleStatus.Running => OperationProposalStatus.Submitted,
                    _ => OperationProposalStatus.Failed,
                };
                if (status == OperationProposalStatus.Failed)
                {
                    failureMessage = handle.Reason
                        ?? $"Canonical approved replay returned unexpected status '{handle.Status}'.";
                }
            }
        }
        catch (OperationCanceledException)
        {
            await CancelClaimedProposalAsync(
                    proposal,
                    approvedBy,
                    canonicalDispatchStarted ? null : OperationHandleStatus.Cancelled)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (!approvalAuditRecorded && ex is not OutOfMemoryException)
        {
            Log.ProposalApprovalAuditFailed(_logger, proposalId, ex);
            failureMessage = "The approval could not be durably audited; actuation did not begin.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: this is the operation-proposal execution boundary.
            // An executor failure must terminate this proposal with a Failed status rather
            // than propagate and leave the proposal stuck in a non-terminal state.
            Log.ProposalExecutionFailed(_logger, proposalId, ex);
            status = OperationProposalStatus.Failed;
            failureMessage = $"Execution failed ({ex.GetType().Name}).";
        }

        var now = DateTimeOffset.UtcNow;
        var resolved = proposal with
        {
            Status = status,
            ResolvedBy = approvedBy,
            ResolvedAt = now,
            ExecutionOperationId = executionOperationId,
            ResolutionReason = failureMessage,
            Plan = failureMessage == null || proposal.Plan.BlockingReasons.Contains(failureMessage, StringComparer.Ordinal)
                ? proposal.Plan
                : proposal.Plan with { BlockingReasons = [.. proposal.Plan.BlockingReasons, failureMessage] }
        };

        using var completionTimeout = new CancellationTokenSource(CompletionPersistenceTimeout);
        await PersistResolutionAsync(resolved, OperationProposalStatus.Executing, completionTimeout.Token).ConfigureAwait(false);
        if (!canonicalDispatchStarted)
        {
            await PersistCanonicalResolutionAsync(resolved, OperationHandleStatus.Failed, completionTimeout.Token)
                .ConfigureAwait(false);
        }
        await PublishApprovedResolutionAsync(resolved, approvedBy, completionTimeout.Token).ConfigureAwait(false);
        return resolved;
    }

    private async Task PublishApprovedResolutionAsync(
        OperationProposal resolved,
        string approvedBy,
        CancellationToken cancellationToken)
    {
        await RecordAutonomyProposalResolutionAsync(
                resolved,
                OpsAutonomyProposalResolution.Approved,
                cancellationToken)
            .ConfigureAwait(false);
        await WriteAuditAsync(
                resolved,
                resolved.Status == OperationProposalStatus.Failed ? "operation.apply_failed" : "operation.applied",
                approvedBy,
                resolved.Status == OperationProposalStatus.Failed ? AuditOutcome.Failure : AuditOutcome.Success,
                cancellationToken)
            .ConfigureAwait(false);
        await _notifier.NotifyResolvedAsync(resolved, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string[] ReplayRoles, string? FailureDetail)> ResolveFolderAndReplayRolesAsync(
        OperationProposal proposal,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var folderCheck = FolderOperationCredential.IsFolderMutation(proposal.OperationId ?? string.Empty)
            ? await FolderApprovalAuthorization.ResolveCurrentRequesterAsync(proposal, services, cancellationToken).ConfigureAwait(false)
            : null;
        if (folderCheck?.Failure is { } folderFailure)
        {
            return ([], folderFailure.Detail);
        }

        var verifiedRoles = folderCheck?.Requester is { } folderRequester
            ? AgentPrincipal.EffectiveRoles(folderRequester)
            : null;
        var replayRoles = await OperationProposalRoleAuthority.ResolveReplayRolesAsync(
                new ProposalReplayRoleContext(proposal, _proposerKeyAuthority, services)
                {
                    VerifiedCurrentRoles = verifiedRoles,
                },
                cancellationToken)
            .ConfigureAwait(false);
        return (replayRoles, null);
    }

    private async Task ValidateCurrentProposerAsync(string? actor, CancellationToken cancellationToken)
    {
        if (!OperationProposerApiKeyAuthority.IsApiKeyActor(actor)) return;
        cancellationToken.ThrowIfCancellationRequested();
        if (_proposerKeyAuthority is null)
            throw new InvalidOperationException(OperationProposerApiKeyAuthority.Refusal);
        await _proposerKeyAuthority.ValidateAsync(actor, cancellationToken).ConfigureAwait(false);
    }

    private async Task ValidateCurrentProposerPlatformAuthorityAsync(
        OperationProposal proposal,
        CancellationToken cancellationToken)
    {
        if (proposal.OperationId is not (WorkflowRollbackOperations.Deploy or WorkflowRollbackOperations.CoordinatedRelease))
        {
            return;
        }

        if (!HasVerifiedRollbackProposerPin(proposal))
        {
            throw new InvalidOperationException(PlatformDeployAuthority.DenialMessage);
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var tenantOptions = scope.ServiceProvider.GetService<IOptions<TenantContextOptions>>()?.Value;
        var multiTenancyEnabled = tenantOptions?.Enabled == true;
        var actor = proposal.RequestedBy;

        if (OperationProposerApiKeyAuthority.IsApiKeyActor(actor))
        {
            if (_proposerKeyAuthority is null)
            {
                throw new InvalidOperationException(OperationProposerApiKeyAuthority.Refusal);
            }

            var keyRecord = await _proposerKeyAuthority.GetCurrentRecordAsync(actor, cancellationToken).ConfigureAwait(false);
            if (multiTenancyEnabled && IsTenantBoundApiKey(keyRecord))
            {
                throw new InvalidOperationException(PlatformDeployAuthority.DenialMessage);
            }

            return;
        }

        if (scope.ServiceProvider.GetService<IPrincipalMembershipSource>() is { } membershipSource
            && TryParseSubjectActor(actor, out var subjectId, out var subjectIssuer))
        {
            var membership = await membershipSource
                .ResolveMembershipAsync(subjectId, subjectIssuer, cancellationToken)
                .ConfigureAwait(false);
            if (membership is not null)
            {
                var multiTenantAdminRoles = tenantOptions?.MultiTenantAdminRoles ?? [];
                var hasPlatformRole = HasAnyRole(membership.Roles, multiTenantAdminRoles);
                var hasAdminRole = hasPlatformRole || HasConfiguredAdminRole(scope.ServiceProvider, membership.Roles);
                if (!membership.IsActive
                    || !hasAdminRole
                    || (multiTenancyEnabled && !string.IsNullOrWhiteSpace(proposal.TenantId) && !hasPlatformRole))
                {
                    throw new InvalidOperationException(PlatformDeployAuthority.DenialMessage);
                }
            }
        }
    }

    private static bool HasConfiguredAdminRole(IServiceProvider services, IReadOnlyList<string> roles)
    {
        if (HasAnyRole(roles, DefaultManagedAdminRoles))
        {
            return true;
        }

        if (services.GetService<IOptions<OidcAuthenticationOptions>>()?.Value.AdminRoles is { Length: > 0 } oidcRoles
            && HasAnyRole(roles, oidcRoles))
        {
            return true;
        }

        return services.GetService<IOptions<Honua.Core.Features.Authorization.AdminRoleOptions>>()?.Value.AdminRoles is { Length: > 0 } adminRoles
            && HasAnyRole(roles, adminRoles);
    }

    private static bool HasAnyRole(IReadOnlyList<string> actualRoles, IReadOnlyList<string> allowedRoles)
    {
        foreach (var role in actualRoles)
        {
            if (string.IsNullOrWhiteSpace(role))
            {
                continue;
            }

            foreach (var allowed in allowedRoles)
            {
                if (!string.IsNullOrWhiteSpace(allowed)
                    && string.Equals(role, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasVerifiedRollbackProposerPin(OperationProposal proposal)
    {
        var rawPayload = proposal.Plan.ExecutionPayload;
        if (string.IsNullOrWhiteSpace(rawPayload) || string.IsNullOrWhiteSpace(proposal.RequestedBy))
        {
            return false;
        }

        try
        {
            var payload = JsonSerializer.Deserialize(
                rawPayload,
                AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload);
            return payload is not null
                && payload.Parameters.TryGetValue(WorkflowRollbackOperations.PlatformAuthorityActorPin, out var verifiedActor)
                && string.Equals(verifiedActor, proposal.RequestedBy, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsTenantBoundApiKey(AdminApiKeyRecord record) =>
        record.Permissions.Any(static permission =>
            permission.StartsWith(AdminApiKeyPermission.ApprovedOperationTenantGrantPrefix, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(permission[AdminApiKeyPermission.ApprovedOperationTenantGrantPrefix.Length..]));

    internal static bool TryParseSubjectActor(string? actor, out string subjectId, out string? subjectIssuer)
    {
        subjectId = string.Empty;
        subjectIssuer = null;
        var key = Honua.Infrastructure.Security.CanonicalSecurityActor.ResolveIdentityKey(actor);
        if (key is null || !key.StartsWith("subject:", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = key["subject:".Length..];
        var separator = rest.IndexOf(':');
        if (separator <= 0 || separator >= rest.Length - 1)
        {
            return false;
        }

        var encodedIssuer = rest[..separator];
        var encodedSubject = rest[(separator + 1)..];
        subjectIssuer = string.Equals(encodedIssuer, "-", StringComparison.Ordinal)
            ? null
            : Uri.UnescapeDataString(encodedIssuer);
        subjectId = Uri.UnescapeDataString(encodedSubject);
        return !string.IsNullOrWhiteSpace(subjectId);
    }

    public async Task<OperationProposal?> RejectProposalAsync(
        string proposalId,
        string rejectedBy,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A rejection reason is required.", nameof(reason));
        }

        var proposal = await _proposalStore.GetAsync(proposalId, cancellationToken).ConfigureAwait(false);
        if (proposal == null)
        {
            return null;
        }

        if (proposal.Status != OperationProposalStatus.AwaitingApproval)
        {
            await ReconcileAutonomyProposalResolutionAsync(proposal, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Proposal '{proposalId}' is '{proposal.Status}' and cannot be rejected.");
        }

        var now = DateTimeOffset.UtcNow;
        var resolved = proposal with
        {
            Status = OperationProposalStatus.Rejected,
            ResolvedBy = rejectedBy,
            ResolutionReason = reason,
            ResolvedAt = now
        };

        await PersistResolutionAsync(resolved, OperationProposalStatus.AwaitingApproval, cancellationToken).ConfigureAwait(false);
        await PersistCanonicalResolutionAsync(resolved, OperationHandleStatus.Rejected, cancellationToken).ConfigureAwait(false);
        await RecordAutonomyProposalResolutionAsync(
                resolved,
                OpsAutonomyProposalResolution.Rejected,
                cancellationToken)
            .ConfigureAwait(false);
        await WriteAuditAsync(resolved, "operation.rejected", rejectedBy, AuditOutcome.Denied, cancellationToken)
            .ConfigureAwait(false);
        await _notifier.NotifyResolvedAsync(resolved, cancellationToken).ConfigureAwait(false);
        return resolved;
    }

    private async Task RecordApprovalAsync(
        OperationProposal proposal,
        string approvedBy,
        CancellationToken cancellationToken)
    {
        var auditId = await WriteAuditAsync(
            proposal, "operation.approved", approvedBy, AuditOutcome.Success, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(auditId))
        {
            throw new InvalidOperationException("Approval audit persistence did not return an identity.");
        }
    }

    private async Task PersistCanonicalResolutionAsync(
        OperationProposal proposal,
        OperationHandleStatus status,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(proposal.Audit.OperationInstanceId))
        {
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var instanceStore = scope.ServiceProvider.GetRequiredService<IOperationInstanceStore>();
        var current = await instanceStore.GetAsync(proposal.Audit.OperationInstanceId, cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
        {
            return;
        }

        await instanceStore.SetAsync(current with
        {
            Status = status,
            ProposalId = proposal.ProposalId,
            UpdatedAt = DateTimeOffset.UtcNow,
            Reason = proposal.ResolutionReason,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OperationGatewayResult> ExecuteDirectAsync(
        OperationGatewayRequest request,
        GuardrailDecision decision,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var invoker = scope.ServiceProvider.GetRequiredService<ICanonicalOperationInvoker>();
        var handle = await invoker.SubmitAsync(
                new OperationRequest
                {
                    OperationId = LegacyOperationIds.For(request.Kind),
                    GatewayRequest = request,
                },
                new OperationPolicyContext
                {
                    CorrelationId = request.CorrelationId,
                    TenantId = request.TenantId,
                    PrincipalId = request.RequestedBy ?? request.RequestedByAgent,
                    Roles = OperationProposalRoleAuthority.CombineRoles(
                        request.RequestedByRoles,
                        OperationProposalRoleAuthority.Classify(request.RequestedByAgent)),
                    OperationInstanceId = request.OperationInstanceId,
                    IdempotencyKey = request.IdempotencyKey,
                    AuthorizationOutcome = "autonomy-authorized",
                    RootProvisioningOperationId = request.RootProvisioningOperationId,
                },
                cancellationToken)
            .ConfigureAwait(false);

        return new OperationGatewayResult
        {
            Outcome = handle.Status switch
            {
                OperationHandleStatus.Completed => OperationGatewayOutcome.Executed,
                OperationHandleStatus.Failed when handle.Reason?.StartsWith(
                    "No executor is registered",
                    StringComparison.Ordinal) == true => OperationGatewayOutcome.NotSupported,
                _ => OperationGatewayOutcome.Failed,
            },
            Decision = decision,
            ExecutionOperationId = handle.JobId,
            AuditId = handle.AuditId,
            Message = handle.Reason ?? handle.Result?.Summary,
        };
    }

    private static bool RequiresNewFolderIdempotencyKey(OperationProposal existing, FolderProposalReuseContext candidate)
        => FolderOperationCredential.IsFolderMutation(candidate.Request.OperationId ?? string.Empty) &&
            !FolderApprovalAuthorization.MatchesExisting(existing, candidate);

    private static OperationGatewayResult NewIdempotencyKeyRequiredResult(GuardrailDecision decision)
        => new()
        {
            Outcome = OperationGatewayOutcome.Blocked,
            Decision = decision,
            Message = FolderApprovalAuthorization.NewIdempotencyKeyRequired
        };

    private static OperationGatewayResult? TryRejectBootstrapProposer(
        OperationGatewayRequest request,
        GuardrailDecision decision) =>
        OperationProposerApiKeyAuthority.IsBootstrapCredentialActor(request.RequestedBy)
        || OperationProposerApiKeyAuthority.IsBootstrapCredentialActor(request.RequestedByAgent)
            ? new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.Blocked,
                Decision = decision,
                Message = OperationProposerApiKeyAuthority.BootstrapRefusal
            }
            : null;

    // Refuses before a person is asked to approve something the requester may not do.
    private async Task<OperationGatewayResult?> TryRefuseRequesterAsync(
        OperationGatewayRequest request, GuardrailDecision decision, CancellationToken cancellationToken)
    {
        if (!ApprovedOperationRequester.ChecksRequesterRights(request.OperationId)) return null;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
        return await ExportProposalAuthorization.RefusalAsync(request, context, cancellationToken).ConfigureAwait(false) is { } refusal
            ? new OperationGatewayResult { Outcome = OperationGatewayOutcome.Blocked, Decision = decision, Message = refusal }
            : null;
    }

    private async Task<OperationGatewayResult> CreateProposalAsync(
        OperationGatewayRequest request,
        GuardrailDecision decision,
        CancellationToken cancellationToken)
    {
        request = ResolveRequestIdentity(request);
        if (TryRejectBootstrapProposer(request, decision) is { } bootstrapRefusal)
            return bootstrapRefusal;

        var plan = request.Plan ?? new OperationProposalPlan { Summary = $"{request.Kind} operation" };
        if (request.ExecutionPayload != null && plan.ExecutionPayload == null)
            plan = plan with { ExecutionPayload = request.ExecutionPayload };
        var clock = TimeProvider.System;
        if (FolderOperationCredential.IsFolderMutation(request.OperationId ?? string.Empty))
        {
            await using var authorizationScope = _scopeFactory.CreateAsyncScope();
            clock = authorizationScope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
            var context = authorizationScope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
            try
            {
                plan = await FolderApprovalAuthorization.PrepareAsync(new(request, plan, context), cancellationToken).ConfigureAwait(false);
            }
            catch (FolderProposalRefusal refusal)
            {
                return new OperationGatewayResult { Outcome = refusal.Outcome, Decision = decision, Message = refusal.Message };
            }
            catch (Exception exception) when (FolderMutationFailure.Handles(exception))
            {
                return new OperationGatewayResult
                {
                    Outcome = OperationGatewayOutcome.Failed,
                    Decision = decision,
                    Message = FolderMutationFailure.From(exception).Detail
                };
            }
        }
        else plan = plan with { FolderAuthorization = null };
        if (await TryRefuseRequesterAsync(request with { Plan = plan }, decision, cancellationToken).ConfigureAwait(false) is { } requesterRefusal)
            return requesterRefusal;
        var hasIdempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey);
        if (hasIdempotencyKey)
        {
            var existing = await FindActiveByIdempotencyKeyAsync(request.Kind, request.OperationId, request.IdempotencyKey!, request.TenantId, cancellationToken)
                .ConfigureAwait(false);
            if (existing != null)
            {
                return RequiresNewFolderIdempotencyKey(existing, new FolderProposalReuseContext(request, plan, clock))
                    ? NewIdempotencyKeyRequiredResult(decision)
                    : ExistingProposalResult(existing, decision, request);
            }
        }

        if (hasIdempotencyKey && request.ActionDiscriminator == OpsActionNames.RedriveDeadLetters
            && request.AutonomyContext?.FindingId != null)
        {
            if (_proposalStore is not IOperationProposalBatchStore batches)
            {
                return new OperationGatewayResult
                {
                    Outcome = OperationGatewayOutcome.Failed,
                    Decision = decision,
                    Message = "Durable approval batch storage is unavailable."
                };
            }

            var batchKey = DeriveProposalId(request.Kind, request.OperationId, request.IdempotencyKey!, request.TenantId);
            var candidateKey = $"{request.IdempotencyKey}:batch:{Guid.NewGuid():N}";
            var candidateId = DeriveProposalId(request.Kind, request.OperationId, candidateKey, request.TenantId);
            var reservedKey = await batches.ReserveBatchAsync(new(batchKey, candidateKey, candidateId), cancellationToken)
                .ConfigureAwait(false);
            request = request with { IdempotencyKey = reservedKey };
            var existing = await FindActiveByIdempotencyKeyAsync(request.Kind, request.OperationId, reservedKey, request.TenantId, cancellationToken)
                .ConfigureAwait(false);
            if (existing != null)
            {
                return RequiresNewFolderIdempotencyKey(existing, new FolderProposalReuseContext(request, plan, clock))
                    ? NewIdempotencyKeyRequiredResult(decision)
                    : ExistingProposalResult(existing, decision, request);
            }
        }

        if (string.IsNullOrWhiteSpace(request.OperationInstanceId))
        {
            var envelope = await CreateCanonicalEnvelopeAsync(request, cancellationToken).ConfigureAwait(false);
            if (envelope.Status == OperationHandleStatus.Failed)
            {
                return new OperationGatewayResult
                {
                    Outcome = OperationGatewayOutcome.Failed,
                    Decision = decision,
                    Message = envelope.Reason,
                };
            }

            // Ruling 4: every approval must join the sealed proposal to the original
            // durable invocation before it can later be replayed.
            request = request with
            {
                OperationInstanceId = envelope.OperationInstanceId,
                CorrelationId = envelope.CorrelationId,
            };
        }

        // Honor the idempotency key on the approval path: a repeated proposal (e.g.
        // propose → refresh → propose) must fold onto the existing active proposal
        // rather than minting a duplicate AwaitingApproval record. The
        // proposal id is derived deterministically from the key so a concurrent
        // duplicate TryCreate collides and we fetch-and-return the winner (race-safe).
        var now = DateTimeOffset.UtcNow;
        var proposalId = hasIdempotencyKey
            ? DeriveProposalId(request.Kind, request.OperationId, request.IdempotencyKey!, request.TenantId)
            : $"proposal-{Guid.NewGuid():N}";
        var proposal = new OperationProposal
        {
            ProposalId = proposalId,
            TenantId = request.TenantId,
            OperationId = request.OperationId,
            ScopeGoverned = request.ScopeGoverned,
            RecognizedScopes = request.RecognizedScopes
                .Where(scope => OperatorScopeCatalog.SupportedScopes.Contains(scope, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(scope => scope, StringComparer.Ordinal)
                .ToArray(),
            Kind = request.Kind,
            ActionDiscriminator = IsBoundedIdentifier(request.ActionDiscriminator, 128)
                ? request.ActionDiscriminator
                : null,
            // Planned is deliberately non-actionable. The proposal transitions to
            // AwaitingApproval only after the durable audit sink assigns its identity.
            Status = OperationProposalStatus.Planned,
            RequestedBy = request.RequestedBy,
            RequestedByAgent = request.RequestedByAgent,
            RequestedByRoles = OperationProposalRoleAuthority.NormalizeNonAgentRoles(request.RequestedByRoles),
            Plan = plan,
            SealedPlanHash = OperationApprovalPlanSeal.Compute(plan),
            IdempotencyRequestFingerprint = request.IdempotencyRequestFingerprint,
            GuardrailDecision = decision,
            AutonomyMetadata = NormalizeAutonomyContext(request.AutonomyContext, actionDiscriminator: request.ActionDiscriminator),
            Evidence = request.Evidence is null
                ? null
                : request.Evidence with { PolicyRevision = ComputePolicyRevision(decision) },
            Audit = new OperationAuditInfo
            {
                OperationInstanceId = request.OperationInstanceId,
                RequestedBy = request.RequestedBy,
                Reason = request.Reason,
                IdempotencyKey = request.IdempotencyKey,
                CorrelationId = request.CorrelationId,
                ProposalId = proposalId,
            },
            CreatedAt = now,
            UpdatedAt = now,
        };

        proposal = proposal with
        {
            Initiation = await CreateInitiationEvidenceAsync(proposal, cancellationToken).ConfigureAwait(false),
        };

        for (var renewal = 0; ; renewal++)
        {
            var creation = await TryCreateProposalAsync(proposal, cancellationToken).ConfigureAwait(false);
            if (creation == ProposalCreation.EvidenceAlreadyUsed)
            {
                return EvidenceAlreadyUsedResult(decision);
            }

            if (creation == ProposalCreation.Created)
            {
                break;
            }

            // Lost a race (or an idempotent replay landed) under the same id: return the winner,
            // unless it can be renewed, in which case the next id asks for a fresh approval.
            var winner = hasIdempotencyKey
                ? await _proposalStore.GetAsync(proposal.ProposalId, cancellationToken).ConfigureAwait(false)
                : null;
            if (winner is null)
            {
                throw new InvalidOperationException("Failed to durably persist the operation proposal.");
            }

            // Renewal ordinals live outside the caller-key hash namespace. A literal
            // caller key ending in "#1" must never alias another key's renewal.
            var renewedId = $"{proposalId}-renewal-{(renewal + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            if (!await TryRenewFinishedProposalAsync(winner, renewedId, cancellationToken).ConfigureAwait(false))
            {
                return RequiresNewFolderIdempotencyKey(winner, new FolderProposalReuseContext(request, plan, clock))
                    ? NewIdempotencyKeyRequiredResult(decision)
                    : ExistingProposalResult(winner, decision, request);
            }

            proposal = proposal with { ProposalId = renewedId, Audit = proposal.Audit with { ProposalId = renewedId } };
        }

        string? auditId = null;
        try
        {
            proposal = await _proposalStore.GetAsync(proposal.ProposalId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The durably persisted operation proposal could not be reloaded.");

            auditId = await WriteAuditAsync(
                    proposal,
                    "operation.proposed",
                    request.RequestedBy ?? request.RequestedByAgent ?? AuditEvent.AnonymousActor,
                    AuditOutcome.Success,
                    cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(auditId))
            {
                await TryFailPlannedProposalAsync(proposal.ProposalId, auditId, CancellationToken.None).ConfigureAwait(false);
                return new OperationGatewayResult
                {
                    Outcome = OperationGatewayOutcome.Failed,
                    Decision = decision,
                    Message = "The proposal was not accepted because durable audit persistence did not return an identity.",
                };
            }

            proposal = proposal with
            {
                Status = OperationProposalStatus.AwaitingApproval,
                Audit = proposal.Audit with { AuditId = auditId },
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            if (!await _proposalStore.TrySetAsync(proposal, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                await TryFailPlannedProposalAsync(proposal.ProposalId, auditId, CancellationToken.None).ConfigureAwait(false);
                return new OperationGatewayResult
                {
                    Outcome = OperationGatewayOutcome.Failed,
                    Decision = decision,
                    AuditId = auditId,
                    Message = "The proposal was not accepted because its durable audit identity could not be joined to the proposal.",
                };
            }

            await PersistCanonicalApprovalAsync(proposal, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await TryFailPlannedProposalAsync(proposal.ProposalId, auditId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await TryFailPlannedProposalAsync(proposal.ProposalId, auditId, CancellationToken.None).ConfigureAwait(false);
            Log.ProposalExecutionFailed(_logger, proposal.ProposalId, ex);
            throw;
        }

        await _notifier.NotifyPendingAsync(proposal, cancellationToken).ConfigureAwait(false);
        await RecordAutonomyProposalRaisedAsync(request, cancellationToken).ConfigureAwait(false);

        return new OperationGatewayResult
        {
            Outcome = OperationGatewayOutcome.ProposalCreated,
            Decision = decision,
            ProposalId = proposal.ProposalId,
            AuditId = auditId,
            BlockingReasons = proposal.Plan.BlockingReasons,
            Message = proposal.Plan.BlockingReasons.Count == 0
                ? "Proposal created and awaiting approval."
                : $"Proposal created and awaiting approval, but plan has blocking reasons: {string.Join("; ", proposal.Plan.BlockingReasons)}",
        };
    }

    private async Task PersistCanonicalApprovalAsync(
        OperationProposal proposal,
        CancellationToken cancellationToken)
    {
        var operationInstanceId = proposal.Audit.OperationInstanceId
            ?? throw new InvalidOperationException("The proposal has no canonical operation instance identity.");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var instanceStore = scope.ServiceProvider.GetRequiredService<IOperationInstanceStore>();
        var current = await instanceStore.GetAsync(operationInstanceId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The accepted operation instance disappeared before approval persistence.");
        await instanceStore.SetAsync(current with
        {
            Status = OperationHandleStatus.RequiresApproval,
            ProposalId = proposal.ProposalId,
            PolicyDecision = PolicyDecisionKind.RequireApproval,
            UpdatedAt = DateTimeOffset.UtcNow,
        }, cancellationToken).ConfigureAwait(false);
    }

    // An expired approval asks again under a renewed id and hands its open batch on. A proposal for an
    // ops finding also renews after any other ending, closing its batch, because the finding id is the
    // key and the condition can need a fix again; a caller's own key stays sealed once decided.
    // An active proposal for a finding is returned before this point, so only a new proposal reaches it.
    private async Task<OperationHandle> CreateCanonicalEnvelopeAsync(
        OperationGatewayRequest request, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IOperationEnvelopeFactory>();
        var context = new OperationPolicyContext
        {
            CorrelationId = request.CorrelationId,
            IdempotencyKey = request.IdempotencyKey,
            TenantId = request.TenantId,
            PrincipalId = request.RequestedBy ?? request.RequestedByAgent,
            Roles = OperationProposalRoleAuthority.CombineRoles(
                request.RequestedByRoles,
                OperationProposalRoleAuthority.Classify(request.RequestedByAgent)),
            AuthorizationOutcome = "gateway-authorized",
            RootProvisioningOperationId = request.RootProvisioningOperationId,
        };
        var renewable = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            && !string.IsNullOrWhiteSpace(request.AutonomyContext?.FindingId);
        return renewable
            ? await new FindingInvocation(factory).AcceptAsync(request.Kind, context, cancellationToken).ConfigureAwait(false)
            : await factory.CreateAcceptedAsync(request.OperationId ?? LegacyOperationIds.For(request.Kind), context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryRenewFinishedProposalAsync(
        OperationProposal winner, string renewedId, CancellationToken cancellationToken)
    {
        var expired = winner.Status == OperationProposalStatus.Expired;
        var renews = expired || (IsFindingProposal(winner) && IsFinished(winner.Status));
        if (_proposalStore is IOperationProposalBatchStore batches)
        {
            if (expired)
            {
                await batches.RetargetOpenBatchAsync(winner.ProposalId, renewedId, cancellationToken).ConfigureAwait(false);
            }
            else if (renews || winner.Status == OperationProposalStatus.Succeeded)
            {
                await batches.CompleteOpenBatchAsync(winner.ProposalId, cancellationToken).ConfigureAwait(false);
            }
        }

        return renews;
    }

    internal static bool IsFindingProposal(OperationProposal proposal)
        => !string.IsNullOrWhiteSpace(proposal.AutonomyMetadata?.FindingId);

    private static bool IsFinished(OperationProposalStatus status) => status is OperationProposalStatus.Succeeded
        or OperationProposalStatus.Failed
        or OperationProposalStatus.Rejected
        or OperationProposalStatus.RolledBack
        or OperationProposalStatus.Cancelled;

    private async Task TryFailPlannedProposalAsync(
        string proposalId,
        string? auditId,
        CancellationToken cancellationToken)
    {
        var proposal = await _proposalStore.GetAsync(proposalId, cancellationToken).ConfigureAwait(false);
        if (proposal is null || proposal.Status != OperationProposalStatus.Planned)
        {
            return;
        }

        var failed = proposal with
        {
            Status = OperationProposalStatus.Failed,
            Audit = string.IsNullOrWhiteSpace(auditId) ? proposal.Audit : proposal.Audit with { AuditId = auditId },
            UpdatedAt = DateTimeOffset.UtcNow,
            ResolvedAt = DateTimeOffset.UtcNow,
            ResolutionReason = "Durable audit acceptance failed.",
        };
        if (!await _proposalStore.TrySetAsync(failed, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await WriteAuditAsync(
                    failed,
                    "operation.proposal_failed",
                    failed.RequestedBy ?? failed.RequestedByAgent ?? AuditEvent.AnonymousActor,
                    AuditOutcome.Failure,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ProposalExecutionFailed(_logger, proposalId, ex);
        }
    }

    private async Task<OperationProposal?> FindActiveByIdempotencyKeyAsync(
        OperationClass kind,
        string? operationId,
        string idempotencyKey,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var active = await _proposalStore.ListActiveAsync(kind, cancellationToken).ConfigureAwait(false);
        return active.FirstOrDefault(
            proposal => !OperationProposalStatuses.HasEnded(proposal.Status)
                && string.Equals(proposal.TenantId, tenantId, StringComparison.Ordinal)
                && string.Equals(proposal.OperationId, operationId, StringComparison.Ordinal)
                && string.Equals(proposal.Audit.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
    }

    private static OperationGatewayResult ExistingProposalResult(
        OperationProposal existing,
        GuardrailDecision decision,
        OperationGatewayRequest request)
    {
        var idempotencyKey = request.IdempotencyKey!;
        if (IsBoundToDifferentRequest(existing, request))
        {
            return new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.Blocked,
                Decision = decision,
                IsIdempotencyConflict = true,
                Message = $"The idempotency key '{idempotencyKey}' is already bound to a different request; use a new key.",
            };
        }

        if (existing.Status != OperationProposalStatus.AwaitingApproval ||
            string.IsNullOrWhiteSpace(existing.Audit.AuditId))
        {
            return new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.Failed,
                Decision = decision,
                Message = "The existing proposal has not completed durable audit acceptance.",
            };
        }

        return new OperationGatewayResult
        {
            Outcome = OperationGatewayOutcome.ProposalCreated,
            Decision = decision,
            ProposalId = existing.ProposalId,
            AuditId = existing.Audit.AuditId,
            BlockingReasons = existing.Plan.BlockingReasons,
            Message = existing.Plan.BlockingReasons.Count == 0
                ? $"Existing proposal returned for idempotency key '{idempotencyKey}'."
                : $"Existing proposal returned for idempotency key '{idempotencyKey}', with blocking reasons: {string.Join("; ", existing.Plan.BlockingReasons)}",
        };
    }

    private static bool IsBoundToDifferentRequest(OperationProposal existing, OperationGatewayRequest request)
        => existing.IdempotencyRequestFingerprint is { } bound
            && !string.Equals(bound, request.IdempotencyRequestFingerprint, StringComparison.Ordinal);

    // Derive a stable proposal id from (kind, descriptor, idempotency key) so a repeated proposal
    // maps to the same durable record, or to the same next link once that record expired. This
    // makes TryCreate collide on a duplicate, giving the gateway a race-safe fetch-and-return.
    private static string DeriveProposalId(OperationClass kind, string? operationId, string idempotencyKey, string? tenantId)
    {
        var key = $"{kind}:{operationId}:{idempotencyKey}";
        var material = System.Text.Encoding.UTF8.GetBytes(tenantId is null ? key : $"{tenantId.Length}:{tenantId}:{key}");
        var hash = System.Security.Cryptography.SHA256.HashData(material);
        return $"proposal-{Convert.ToHexString(hash)[..32].ToLowerInvariant()}";
    }

    private async Task PersistResolutionAsync(
        OperationProposal proposal,
        OperationProposalStatus requiredSourceStatus,
        CancellationToken cancellationToken)
    {
        // Refresh-and-retry on optimistic version conflict so concurrent
        // notifications/reconcilers do not lose the resolution write. A retry is legal
        // only while the stored status is still the status this caller claimed from.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await _proposalStore.TrySetAsync(proposal, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var latest = await _proposalStore.GetAsync(proposal.ProposalId, cancellationToken).ConfigureAwait(false);
            if (latest == null)
            {
                throw new InvalidOperationException($"Proposal '{proposal.ProposalId}' disappeared during resolution.");
            }

            // Reject may only land from AwaitingApproval. Approve completion and claim
            // compensation may only land from Executing. Executing is not terminal, so a
            // status check that only refuses terminal values lets a concurrent reject
            // overwrite a claimed proposal.
            if (latest.Status != requiredSourceStatus)
            {
                throw new InvalidOperationException(
                    $"Proposal '{proposal.ProposalId}' is '{latest.Status}' and can no longer be resolved from '{requiredSourceStatus}'.");
            }

            // Only the version was bumped (e.g. a notification write); the status is still
            // the required source so it is safe to retry with the refreshed version.
            proposal = proposal with { Version = latest.Version };
        }

        throw new InvalidOperationException(
            $"Failed to persist resolution for proposal '{proposal.ProposalId}' after repeated version conflicts.");
    }

    private async Task<OperationInitiationEvidence> CreateInitiationEvidenceAsync(
        OperationProposal proposal, CancellationToken cancellationToken)
    {
        var initiation = _initiationResolver is null
            ? (Kind: OperationInitiationKind.Unknown, Channel: OperationInitiationChannel.Unknown)
            : await _initiationResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
        return new OperationInitiationEvidence
        {
            Version = OperationInitiationEvidence.CurrentVersion,
            Kind = initiation.Kind,
            Channel = initiation.Channel,
            PrincipalId = proposal.RequestedBy,
            TenantId = proposal.TenantId,
            PlanHash = proposal.SealedPlanHash!,
            PolicyRevision = ComputePolicyRevision(proposal.GuardrailDecision!),
            AcceptedAt = proposal.CreatedAt,
        };
    }

    // Refuses an invalid approval before proposer and evidence checks, without spending the capability nonce.
    private Task<OperationHumanApprovalEvidence> PreCheckHumanApprovalAsync(
        OperationProposal proposal, OperationProposalApprovalContext approval, CancellationToken cancellationToken)
        => AuditHumanApprovalAsync(new(proposal, approval), verifier => verifier is OperationHumanApprovalAuthority authority
            ? authority.ValidateWithoutConsumingAsync(proposal, approval, cancellationToken)
            : verifier.VerifyAsync(proposal, approval, cancellationToken), cancellationToken);

    private Task<OperationHumanApprovalEvidence> VerifyHumanApprovalAsync(
        OperationProposal proposal, OperationProposalApprovalContext approval, CancellationToken cancellationToken)
        => AuditHumanApprovalAsync(new(proposal, approval),
            verifier => verifier.VerifyAsync(proposal, approval, cancellationToken), cancellationToken);

    private async Task<OperationHumanApprovalEvidence> AuditHumanApprovalAsync(
        HumanApprovalAttempt attempt,
        Func<IOperationHumanApprovalVerifier, Task<OperationHumanApprovalEvidence>> verify,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_humanApprovalVerifier is null) throw new HumanApprovalRequiredException();
            return await verify(_humanApprovalVerifier).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception) when (exception is not ServiceUnavailableException)
        {
            await OperationApprovalDenialRecorder.RecordAsync(_scopeFactory,
                new()
                {
                    Subject = OperationApprovalDenialSubject.For(attempt.Proposal),
                    Actor = attempt.Approval.ApprovedBy,
                    Reason = OperationApprovalDenialRecorder.HumanApprovalReason(exception),
                    Decision = OperationApprovalDecision.Approve,
                },
                cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private readonly record struct HumanApprovalAttempt(
        OperationProposal Proposal, OperationProposalApprovalContext Approval);

    // The claim is a compare-and-swap, and a lost claim throws instead of double-applying the proposal.
    private async Task<OperationProposal> ClaimForExecutionAsync(
        OperationProposal proposal,
        OperationProposalApprovalContext approval,
        CancellationToken cancellationToken)
    {
        // Revalidate expiry after proposer evidence work, before attempting the exact reviewed version.
        var humanApproval = await VerifyHumanApprovalAsync(proposal, approval, cancellationToken).ConfigureAwait(false);
        var payload = proposal.Kind == OperationClass.Deploy
            ? Honua.ControlPlane.Executors.DeployExecutionPayload.Parse(proposal.Plan.ExecutionPayload)
            : null;
        var claiming = proposal with
        {
            Status = OperationProposalStatus.Executing,
            ResolvedBy = humanApproval.ActorId,
            HumanApproval = humanApproval,
            ExecutionOperationId = proposal.Kind == OperationClass.Deploy && payload is not null
                ? DurableRestoreQueue.CreateId() : proposal.ExecutionOperationId,
        };
        if (await _proposalStore.TrySetAsync(claiming, cancellationToken: cancellationToken).ConfigureAwait(false))
            return claiming with { Version = proposal.Version + 1 };

        throw new InvalidOperationException(
            "The proposal changed while approval was being claimed. Reopen its review before approving again.");
    }

    private async Task CancelClaimedProposalAsync(
        OperationProposal proposal,
        string actor,
        OperationHandleStatus? canonicalResolution)
    {
        var now = DateTimeOffset.UtcNow;
        var resolved = proposal with
        {
            Status = OperationProposalStatus.Cancelled,
            ResolvedBy = actor,
            ResolvedAt = now,
            UpdatedAt = now,
            ResolutionReason = canonicalResolution is null
                ? "Approved replay was cancelled after canonical dispatch began."
                : "Approved replay was cancelled before actuation began; no side effect occurred.",
        };
        await PersistResolutionAsync(resolved, OperationProposalStatus.Executing, CancellationToken.None).ConfigureAwait(false);
        if (canonicalResolution is { } canonicalStatus)
        {
            await PersistCanonicalResolutionAsync(resolved, canonicalStatus, CancellationToken.None)
                .ConfigureAwait(false);
        }
        await WriteAuditAsync(resolved, "operation.cancelled", actor, AuditOutcome.Failure, CancellationToken.None)
            .ConfigureAwait(false);
        await _notifier.NotifyResolvedAsync(resolved, CancellationToken.None).ConfigureAwait(false);
    }

    // Best-effort read of the ops-action name from an AdminConfigChange execution
    // payload ({action, target, params}). Returns null for absent/blank/malformed
    // payloads; a malformed payload then resolves to the base tier and the real applier
    // fails it closed (never partial application).
    private static string? TryReadActionDiscriminator(string? executionPayload)
    {
        if (string.IsNullOrWhiteSpace(executionPayload))
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(executionPayload);
            if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                document.RootElement.TryGetProperty("action", out var action) &&
                action.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var name = action.GetString();
                return string.IsNullOrWhiteSpace(name) ? null : name;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Malformed payload — leave the discriminator unset; the applier fails closed.
        }

        return null;
    }

    private OperationGatewayRequest ResolveRequestIdentity(OperationGatewayRequest request)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
        var resolved = request with
        {
            TenantId = ResolveTenantId(request.TenantId),
            RequestedByRoles = OperationProposalRoleAuthority.NormalizeNonAgentRoles(request.RequestedByRoles),
        };
        if (context?.User.Identity?.IsAuthenticated != true)
        {
            return resolved;
        }

        var contextRoles = OperationProposalRoleAuthority.NormalizeNonAgentRoles(
            Honua.Infrastructure.Authentication.AgentPrincipal.EffectiveRoles(context));
        resolved = resolved with { RequestedByRoles = contextRoles };

        if (!Honua.Infrastructure.Authentication.AgentPrincipal.IsAgentRequest(context))
        {
            return resolved;
        }

        var actor = AuditContextResolver.ResolveCanonicalActor(context).Actor;
        return resolved with { RequestedBy = actor, RequestedByAgent = actor };
    }

    private string? ResolveTenantId(string? suppliedTenantId)
    {
        using var scope = _scopeFactory.CreateScope();
        var httpContext = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
        return httpContext is null
            ? suppliedTenantId
            : httpContext.RequestServices.GetService<ITenantContext>()?.TenantId;
    }

    private static OperationGatewayRequest RebuildRequest(OperationProposal proposal) => new()
    {
        OperationId = proposal.OperationId,
        TenantId = proposal.TenantId,
        OperationInstanceId = proposal.Audit.OperationInstanceId,
        Kind = proposal.Kind,
        RequestedBy = proposal.RequestedBy,
        RequestedByAgent = proposal.RequestedByAgent,
        RequestedByRoles = proposal.RequestedByRoles,
        Reason = proposal.Audit.Reason,
        CorrelationId = proposal.Audit.CorrelationId,
        IdempotencyKey = proposal.Audit.IdempotencyKey,
        Plan = proposal.Plan,
        ExecutionPayload = proposal.Plan.ExecutionPayload,
        ActionDiscriminator = proposal.ActionDiscriminator ?? proposal.AutonomyMetadata?.ActionDiscriminator,
        AutonomyContext = proposal.AutonomyMetadata is null
            ? null
            : new OperationGatewayAutonomyContext
            {
                FindingId = proposal.AutonomyMetadata.FindingId,
                Rule = proposal.AutonomyMetadata.Rule,
                Severity = proposal.AutonomyMetadata.Severity,
                ActionDiscriminator = proposal.AutonomyMetadata.ActionDiscriminator,
                ActionMarkedAutoSafe = proposal.AutonomyMetadata.ActionMarkedAutoSafe,
                BlastRadius = proposal.AutonomyMetadata.BlastRadius,
                EvidenceRefs = proposal.AutonomyMetadata.EvidenceRefs,
            },
        Evidence = proposal.Evidence,
    };

    internal static string ComputePolicyRevision(GuardrailDecision decision)
    {
        var material = System.Text.Encoding.UTF8.GetBytes(
            $"{decision.OperationClass}|{decision.Tier}|{decision.Edition}|{decision.Source}");
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(material));
    }

    private async Task<OpsAutonomyRouteDecision> EvaluateAutonomyAsync(
        OperationGatewayRequest request,
        GuardrailDecision decision,
        string? actionDiscriminator,
        CancellationToken cancellationToken)
    {
        if (request.AutonomyContext is null)
        {
            return new OpsAutonomyRouteDecision { ShouldAutoApply = false, Reason = "no-autonomy-context" };
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var evaluator = scope.ServiceProvider.GetService<IOpsAutonomyEvaluator>();
        if (evaluator is null)
        {
            return new OpsAutonomyRouteDecision { ShouldAutoApply = false, Reason = "autonomy-evaluator-unavailable" };
        }

        return await evaluator
            .EvaluateRouteAsync(request, decision, actionDiscriminator, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<OperationGatewayResult> ExecuteAutonomousAsync(
        OperationGatewayRequest request,
        OpsAutonomyRouteDecision autonomy,
        CancellationToken cancellationToken)
    {
        var directDecision = autonomy.Decision
            ?? throw new InvalidOperationException("Autonomy route decision did not include a direct-execute guardrail decision.");

        await using var convergenceScope = _scopeFactory.CreateAsyncScope();
        var convergence = convergenceScope.ServiceProvider
            .GetServices<IAutonomousOperationConvergence>()
            .FirstOrDefault(candidate => candidate.CanHandle(request));
        if (convergence is null)
        {
            var message = $"No post-action convergence verifier is registered for autonomous action "
                + $"'{request.ActionDiscriminator ?? request.Kind.ToString()}'; the action was not executed; manual intervention required.";
            return await CompleteAutonomyAsync(
                    request,
                    autonomy,
                    directDecision,
                    OperationGatewayOutcome.Failed,
                    OpsAutonomyActionOutcome.Failed,
                    operationId: null,
                    message,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        OperationGatewayResult execution;
        try
        {
            execution = await ExecuteDirectAsync(
                    request,
                    directDecision,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await RecordPostInvocationCancellationAsync(
                    request,
                    autonomy,
                    operationId: null,
                    "Autonomous execution was canceled after actuator invocation; the underlying state is indeterminate; manual intervention required.")
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            Log.AutonomyExecutionFailed(_logger, request.AutonomyContext?.FindingId ?? string.Empty, request.ActionDiscriminator ?? request.Kind.ToString(), ex);
            var message = $"Autonomous execution failed ({ex.GetType().Name}).";
            await CompleteAutonomyAsync(
                    request,
                    autonomy,
                    directDecision,
                    OperationGatewayOutcome.Failed,
                    OpsAutonomyActionOutcome.Failed,
                    operationId: null,
                    message,
                    cancellationToken)
                .ConfigureAwait(false);
            throw;
        }

        if (execution.Outcome != OperationGatewayOutcome.Executed)
        {
            return await CompleteAutonomyAsync(
                    request,
                    autonomy,
                    directDecision,
                    execution.Outcome,
                    OpsAutonomyActionOutcome.Failed,
                    execution.ExecutionOperationId,
                    execution.Message ?? "The autonomous actuator did not execute.",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await WriteAutonomyAuditAsync(
                request,
                "operation.auto_executed",
                AuditOutcome.Success,
                execution.Message,
                execution.ExecutionOperationId,
                cancellationToken)
            .ConfigureAwait(false);

        AutonomousVerificationResult verification;
        try
        {
            verification = await convergence
                .VerifyAsync(request, execution.ExecutionOperationId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await RecordPostInvocationCancellationAsync(
                    request,
                    autonomy,
                    execution.ExecutionOperationId,
                    "Post-action verification was canceled after execution; the underlying state is indeterminate; manual intervention required.")
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: a failure verifying the post-action state must not
            // propagate and abort autonomy handling; it is mapped to an Indeterminate
            // verification result so the caller routes to manual intervention below.
            Log.AutonomyVerificationFailed(_logger, request.AutonomyContext?.FindingId ?? string.Empty, execution.ExecutionOperationId ?? string.Empty, ex);
            verification = new AutonomousVerificationResult(
                AutonomousVerificationState.Indeterminate,
                $"Post-action verification could not complete ({ex.GetType().Name}).");
        }

        await WriteAutonomyAuditAsync(
                request,
                "operation.auto_verified",
                verification.State == AutonomousVerificationState.Converged
                    ? AuditOutcome.Success
                    : AuditOutcome.Failure,
                verification.Message,
                execution.ExecutionOperationId,
                cancellationToken)
            .ConfigureAwait(false);

        if (verification.State == AutonomousVerificationState.Converged)
        {
            var message = $"Auto-applied by autonomy policy for rule '{request.AutonomyContext?.Rule}'; "
                + $"convergence verified: {verification.Message}";
            return await CompleteAutonomyAsync(
                    request,
                    autonomy,
                    directDecision,
                    OperationGatewayOutcome.Executed,
                    OpsAutonomyActionOutcome.Succeeded,
                    execution.ExecutionOperationId,
                    message,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (!convergence.SupportsCompensation(request))
        {
            var gatewayOutcome = verification.State == AutonomousVerificationState.Indeterminate
                ? OperationGatewayOutcome.Indeterminate
                : OperationGatewayOutcome.Failed;
            var autonomyOutcome = verification.State == AutonomousVerificationState.Indeterminate
                ? OpsAutonomyActionOutcome.Indeterminate
                : OpsAutonomyActionOutcome.Failed;
            var message = $"Post-action verification {DescribeVerification(verification.State)}: {verification.Message}; "
                + $"compensation is not supported for action '{request.ActionDiscriminator ?? request.Kind.ToString()}'; "
                + "manual intervention required.";
            return await CompleteAutonomyAsync(
                    request,
                    autonomy,
                    directDecision,
                    gatewayOutcome,
                    autonomyOutcome,
                    execution.ExecutionOperationId,
                    message,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        AutonomousCompensationResult compensation;
        try
        {
            compensation = await convergence
                .CompensateAsync(request, execution.ExecutionOperationId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var message = $"Post-action verification {DescribeVerification(verification.State)}: {verification.Message}; "
                + "compensation was canceled and the underlying state is indeterminate; manual intervention required.";
            await RecordPostInvocationCancellationAsync(
                    request,
                    autonomy,
                    execution.ExecutionOperationId,
                    message)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: a failure running compensation must not propagate and
            // abort autonomy handling; it is mapped to an Indeterminate compensation result
            // so the caller routes to manual intervention below.
            Log.AutonomyCompensationFailed(_logger, request.AutonomyContext?.FindingId ?? string.Empty, execution.ExecutionOperationId ?? string.Empty, ex);
            compensation = new AutonomousCompensationResult(
                AutonomousCompensationState.Indeterminate,
                $"Compensation could not complete ({ex.GetType().Name}).");
        }

        await WriteAutonomyAuditAsync(
                request,
                "operation.auto_compensated",
                compensation.State == AutonomousCompensationState.RolledBack
                    ? AuditOutcome.Success
                    : AuditOutcome.Failure,
                compensation.Message,
                execution.ExecutionOperationId,
                cancellationToken)
            .ConfigureAwait(false);

        if (compensation.State == AutonomousCompensationState.RolledBack)
        {
            var message = $"Post-action verification {DescribeVerification(verification.State)}: {verification.Message}; "
                + $"compensation succeeded: {compensation.Message}";
            return await CompleteAutonomyAsync(
                    request,
                    autonomy,
                    directDecision,
                    OperationGatewayOutcome.RolledBack,
                    OpsAutonomyActionOutcome.RolledBack,
                    execution.ExecutionOperationId,
                    message,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var indeterminateMessage = $"Post-action verification {DescribeVerification(verification.State)}: {verification.Message}; "
            + $"compensation {DescribeCompensation(compensation.State)}: {compensation.Message}; "
            + "the final state is indeterminate; manual intervention required.";
        return await CompleteAutonomyAsync(
                request,
                autonomy,
                directDecision,
                OperationGatewayOutcome.Indeterminate,
                OpsAutonomyActionOutcome.Indeterminate,
                execution.ExecutionOperationId,
                indeterminateMessage,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<OperationGatewayResult> CompleteAutonomyAsync(
        OperationGatewayRequest request,
        OpsAutonomyRouteDecision autonomy,
        GuardrailDecision decision,
        OperationGatewayOutcome gatewayOutcome,
        OpsAutonomyActionOutcome autonomyOutcome,
        string? operationId,
        string message,
        CancellationToken cancellationToken)
    {
        await RecordAutonomyOutcomeAsync(
                autonomy,
                autonomyOutcome,
                operationId,
                message,
                cancellationToken)
            .ConfigureAwait(false);
        await WriteAutonomyAuditAsync(
                request,
                GetTerminalAutonomyAuditAction(autonomyOutcome),
                autonomyOutcome == OpsAutonomyActionOutcome.Succeeded
                    ? AuditOutcome.Success
                    : AuditOutcome.Failure,
                message,
                operationId,
                cancellationToken)
            .ConfigureAwait(false);
        await NotifyAutonomyAsync(
                request,
                autonomyOutcome,
                operationId,
                message,
                cancellationToken)
            .ConfigureAwait(false);

        return new OperationGatewayResult
        {
            Outcome = gatewayOutcome,
            Decision = decision,
            ExecutionOperationId = operationId,
            Message = message,
        };
    }

    private async Task RecordPostInvocationCancellationAsync(
        OperationGatewayRequest request,
        OpsAutonomyRouteDecision autonomy,
        string? operationId,
        string message)
    {
        // The caller token is already canceled. Use a short independent budget so the durable
        // reservation, audit row, and manual-intervention alert are not silently lost, while
        // still bounding shutdown latency.
        using var evidenceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await CompleteAutonomyAsync(
                    request,
                    autonomy,
                    autonomy.Decision
                        ?? throw new InvalidOperationException("Autonomy route decision did not include a direct-execute guardrail decision."),
                    OperationGatewayOutcome.Canceled,
                    OpsAutonomyActionOutcome.Canceled,
                    operationId,
                    message,
                    evidenceTimeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: never replace the caller's OperationCanceledException
            // with a secondary evidence persistence failure. The source-generated log is the
            // last-resort breadcrumb.
            Log.AutonomyCancellationEvidenceFailed(
                _logger,
                request.AutonomyContext?.FindingId ?? request.Kind.ToString(),
                ex);
        }
    }

    private static string DescribeVerification(AutonomousVerificationState state)
        => state == AutonomousVerificationState.Failed ? "failed" : "was indeterminate";

    private static string DescribeCompensation(AutonomousCompensationState state)
        => state == AutonomousCompensationState.Failed ? "failed" : "was indeterminate";

    private static string GetTerminalAutonomyAuditAction(OpsAutonomyActionOutcome outcome)
        => outcome switch
        {
            OpsAutonomyActionOutcome.Succeeded => "operation.auto_applied",
            OpsAutonomyActionOutcome.Failed => "operation.auto_failed",
            OpsAutonomyActionOutcome.RolledBack => "operation.auto_rolled_back",
            OpsAutonomyActionOutcome.Indeterminate => "operation.auto_indeterminate",
            OpsAutonomyActionOutcome.Canceled => "operation.auto_canceled",
            _ => "operation.auto_indeterminate",
        };

    private async Task RecordAutonomyOutcomeAsync(
        OpsAutonomyRouteDecision autonomy,
        OpsAutonomyActionOutcome outcome,
        string? operationId,
        string? message,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var evaluator = scope.ServiceProvider.GetService<IOpsAutonomyEvaluator>();
        if (evaluator is not null)
        {
            await evaluator.RecordAutoActionOutcomeAsync(
                    autonomy,
                    outcome,
                    operationId,
                    message,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task RecordAutonomyProposalRaisedAsync(
        OperationGatewayRequest request,
        CancellationToken cancellationToken)
    {
        if (request.AutonomyContext is null)
        {
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var evaluator = scope.ServiceProvider.GetService<IOpsAutonomyEvaluator>();
        if (evaluator is not null)
        {
            await evaluator.RecordProposalRaisedAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RecordAutonomyProposalResolutionAsync(
        OperationProposal proposal,
        OpsAutonomyProposalResolution resolution,
        CancellationToken cancellationToken)
    {
        if (proposal.AutonomyMetadata is null)
        {
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var evaluator = scope.ServiceProvider.GetService<IOpsAutonomyEvaluator>();
        if (evaluator is not null)
        {
            await evaluator.RecordProposalResolutionAsync(proposal, resolution, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task ReconcileAutonomyProposalResolutionAsync(
        OperationProposal proposal,
        CancellationToken cancellationToken)
    {
        if (proposal.ResolvedAt is null || string.IsNullOrWhiteSpace(proposal.ResolvedBy))
        {
            return Task.CompletedTask;
        }

        var resolution = proposal.Status == OperationProposalStatus.Rejected
            ? OpsAutonomyProposalResolution.Rejected
            : OpsAutonomyProposalResolution.Approved;
        return RecordAutonomyProposalResolutionAsync(proposal, resolution, cancellationToken);
    }

    // The gateway is a singleton but IAuditLog is scoped (PostgresAuditLog needs a
    // per-operation DB connection), so resolve it from a fresh scope per audit write
    // rather than capturing it as a constructor dependency. Capturing the scoped
    // service would be a captive dependency and fails DI scope validation at startup
    // under the durable control-plane path.
    private async Task<string?> WriteAuditAsync(
        OperationProposal proposal,
        string action,
        string actor,
        AuditOutcome outcome,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog>();
        return await auditLog.RecordAsync(
            new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                EventType = AuditEventType.AdminAction,
                Actor = string.IsNullOrWhiteSpace(actor) ? AuditEvent.AnonymousActor : actor,
                ActorType = string.IsNullOrWhiteSpace(actor) ? AuditActorType.Anonymous
                    : OperationSystemActors.IsSystem(actor) ? AuditActorType.System : AuditActorType.UserId,
                ActorAgent = action == "operation.proposed" ? proposal.RequestedByAgent : null,
                ResourceType = "operation_proposal",
                ResourceId = proposal.ProposalId,
                Action = action,
                Outcome = outcome,
                CorrelationId = proposal.Audit.CorrelationId ?? proposal.ProposalId,
                Details = BuildProposalAuditDetails(proposal),
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteAutonomyAuditAsync(
        OperationGatewayRequest request,
        string action,
        AuditOutcome outcome,
        string? message,
        string? operationId,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog>();
        var actor = request.RequestedBy ?? request.RequestedByAgent ?? AuditEvent.AnonymousActor;
        var actorType = request.RequestedBy is null && request.RequestedByAgent is not null
            ? AuditActorType.System
            : request.RequestedBy is null
                ? AuditActorType.Anonymous
                : AuditActorType.UserId;
        await auditLog.RecordAsync(
            new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                EventType = AuditEventType.AdminAction,
                Actor = string.IsNullOrWhiteSpace(actor) ? AuditEvent.AnonymousActor : actor,
                ActorType = actorType,
                ActorAgent = request.RequestedByAgent,
                ResourceType = "operation_autonomy",
                ResourceId = request.AutonomyContext?.FindingId ?? request.IdempotencyKey ?? request.Kind.ToString(),
                Action = action,
                Outcome = outcome,
                CorrelationId = request.CorrelationId
                    ?? operationId
                    ?? request.AutonomyContext?.FindingId
                    ?? Guid.NewGuid().ToString("N"),
                Details = BuildAutonomyAuditDetails(request, message, operationId),
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildAutonomyAuditDetails(
        OperationGatewayRequest request,
        string? message,
        string? operationId)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", request.Kind.ToString());
            writer.WriteString("rule", request.AutonomyContext?.Rule ?? string.Empty);
            writer.WriteString("findingId", request.AutonomyContext?.FindingId ?? string.Empty);
            writer.WriteString("actionDiscriminator", request.ActionDiscriminator ?? request.AutonomyContext?.ActionDiscriminator ?? string.Empty);
            writer.WriteString("operationId", operationId ?? string.Empty);
            writer.WriteStartArray("evidenceRefs");
            if (request.AutonomyContext?.EvidenceRefs is { Count: > 0 } evidenceRefs)
            {
                foreach (var evidenceRef in evidenceRefs)
                {
                    writer.WriteStringValue(evidenceRef ?? string.Empty);
                }
            }

            writer.WriteEndArray();
            writer.WriteString("message", message ?? string.Empty);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string BuildProposalAuditDetails(OperationProposal proposal)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", proposal.Kind.ToString());
            writer.WriteString("status", proposal.Status.ToString());
            writer.WriteString("rule", proposal.AutonomyMetadata?.Rule ?? string.Empty);
            writer.WriteString("findingId", proposal.AutonomyMetadata?.FindingId ?? string.Empty);
            writer.WriteString("actionDiscriminator", proposal.AutonomyMetadata?.ActionDiscriminator ?? string.Empty);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static OperationProposalAutonomyMetadata? NormalizeAutonomyContext(
        OperationGatewayAutonomyContext? context,
        string? actionDiscriminator)
    {
        if (context is null ||
            !IsBoundedIdentifier(context.FindingId, 256) ||
            !IsBoundedIdentifier(context.Rule, 128))
        {
            return null;
        }

        return new OperationProposalAutonomyMetadata
        {
            FindingId = context.FindingId,
            Rule = context.Rule,
            Severity = context.Severity,
            ActionDiscriminator = IsBoundedIdentifier(actionDiscriminator ?? context.ActionDiscriminator, 128)
                ? actionDiscriminator ?? context.ActionDiscriminator
                : null,
            ActionMarkedAutoSafe = context.ActionMarkedAutoSafe,
            BlastRadius = Math.Max(1, context.BlastRadius),
            EvidenceRefs = context.EvidenceRefs
                .Where(static value => IsBoundedIdentifier(value, 256))
                .Take(16)
                .ToArray(),
        };
    }

    private static bool IsBoundedIdentifier(string? value, int maxLength)
        => !string.IsNullOrWhiteSpace(value)
            && value.Length <= maxLength
            && value.All(static ch => ch is >= ' ' and <= '~');

    private async Task NotifyAutonomyAsync(
        OperationGatewayRequest request,
        OpsAutonomyActionOutcome outcome,
        string? operationId,
        string? message,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var notifier = scope.ServiceProvider.GetService<OpsNotificationService>();
            if (notifier is null)
            {
                return;
            }

            var context = request.AutonomyContext;
            var findingId = context?.FindingId ?? request.IdempotencyKey ?? request.Kind.ToString();
            var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = request.Kind.ToString(),
                ["outcome"] = outcome.ToString(),
            };
            AddAttribute(attributes, "rule", context?.Rule);
            AddAttribute(attributes, "findingId", context?.FindingId);
            AddAttribute(attributes, "operationId", operationId);
            AddAttribute(attributes, "message", message);
            if (context?.EvidenceRefs is { Count: > 0 } evidenceRefs)
            {
                attributes["evidenceRefs"] = string.Join(",", evidenceRefs);
            }

            var (severity, title) = outcome switch
            {
                OpsAutonomyActionOutcome.Succeeded => (AlertSeverity.Info, "Autonomous remediation converged"),
                OpsAutonomyActionOutcome.RolledBack => (AlertSeverity.Warning, "Autonomous remediation rolled back"),
                OpsAutonomyActionOutcome.Indeterminate => (AlertSeverity.Warning, "Autonomous remediation requires manual intervention"),
                OpsAutonomyActionOutcome.Canceled => (AlertSeverity.Warning, "Autonomous remediation canceled after invocation"),
                _ => (AlertSeverity.Warning, "Autonomous remediation failed"),
            };

            await notifier.NotifyAsync(
                    new OpsNotification
                    {
                        Source = "ops-autonomy",
                        Severity = severity,
                        Title = title,
                        Body = message ?? $"Autonomous remediation outcome: {outcome}.",
                        DedupeIdentifier = $"{findingId}:{outcome}",
                        Attributes = attributes,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.AutonomyNotificationFailed(_logger, request.AutonomyContext?.FindingId ?? request.Kind.ToString(), ex);
        }
    }

    private static void AddAttribute(Dictionary<string, string> attributes, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            attributes[key] = value;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9200, LogLevel.Information, "Routed {Kind} operation to tier {Tier} ({Source})")]
        public static partial void OperationRouted(ILogger logger, string kind, string tier, string source);

        [LoggerMessage(9201, LogLevel.Error, "Execution of approved proposal {ProposalId} failed")]
        public static partial void ProposalExecutionFailed(ILogger logger, string proposalId, Exception exception);

        [LoggerMessage(9206, LogLevel.Error, "Approval audit for proposal {ProposalId} failed before actuation")]
        public static partial void ProposalApprovalAuditFailed(ILogger logger, string proposalId, Exception exception);

        [LoggerMessage(9204, LogLevel.Warning, "Failed to enqueue ops-autonomy notification for finding {FindingId}")]
        public static partial void AutonomyNotificationFailed(ILogger logger, string findingId, Exception exception);

        [LoggerMessage(9205, LogLevel.Error, "Failed to persist canceled ops-autonomy evidence for finding {FindingId}")]
        public static partial void AutonomyCancellationEvidenceFailed(ILogger logger, string findingId, Exception exception);

        [LoggerMessage(9207, LogLevel.Error, "Autonomous execution failed for finding {FindingId} ({Action})")]
        public static partial void AutonomyExecutionFailed(ILogger logger, string findingId, string action, Exception exception);

        [LoggerMessage(9208, LogLevel.Warning, "Post-action verification failed for finding {FindingId} (operation {OperationId})")]
        public static partial void AutonomyVerificationFailed(ILogger logger, string findingId, string operationId, Exception exception);

        [LoggerMessage(9209, LogLevel.Error, "Autonomous compensation failed for finding {FindingId} (operation {OperationId})")]
        public static partial void AutonomyCompensationFailed(ILogger logger, string findingId, string operationId, Exception exception);
    }
}

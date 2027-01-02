// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Features.Operations.Services;

public sealed partial class OperationDispatcher : IOperationInvoker, IOperationProposalSubmitter
{
    private static readonly TimeSpan PostActuationPersistenceTimeout = TimeSpan.FromSeconds(10);

    private readonly IOperationCatalog _catalog;
    private readonly Dictionary<string, IOperationExecutor> _executors;
    private readonly IOperationPolicyDecisionPoint _policy;
    private readonly IOperationApprovalBridge? _approvalBridge;
    private readonly IOperationInstanceStore _instanceStore;
    private readonly IAuditLog _auditLog;
    private readonly OperationEnvelopeFactory _envelopeFactory;
    private readonly IOperationApprovalReplayVerifier? _approvalReplayVerifier;
    private readonly IOperationApprovalCoverageVerifier? _approvalCoverageVerifier;
    private readonly TimeProvider _clock;
    private readonly IAgentAuthorityStore? _agentAuthorityStore;
    private readonly OperationFaultLog _faultLog;

    public OperationDispatcher(
        IOperationCatalog catalog,
        IEnumerable<IOperationExecutor> executors,
        IOperationPolicyDecisionPoint policy,
        TimeProvider clock,
        IOperationApprovalBridge? approvalBridge = null,
        IOperationInstanceStore? instanceStore = null,
        IAuditLog? auditLog = null,
        OperationActuationGuards? guards = null,
        ILogger<OperationDispatcher>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(executors);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(clock);
        _catalog = catalog;
        _policy = policy;
        _clock = clock;
        _approvalBridge = approvalBridge;
        _instanceStore = instanceStore ?? new VolatileOperationInstanceStore();
        _auditLog = auditLog ?? new VolatileOperationAuditLog();
        _faultLog = new OperationFaultLog(logger ?? NullLogger<OperationDispatcher>.Instance);
        _envelopeFactory = new OperationEnvelopeFactory(_instanceStore, _auditLog, clock, logger);
        _approvalReplayVerifier = guards?.ApprovalReplayVerifier;
        _approvalCoverageVerifier = guards?.ApprovalCoverageVerifier;
        _agentAuthorityStore = guards?.AgentAuthorityStore;
        _executors = executors.ToDictionary(executor => executor.OperationId, StringComparer.Ordinal);
    }

    public async Task<OperationValidation> ValidateAsync(
        OperationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var executor = ResolveExecutor(request.OperationId);
        return await executor.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public Task<OperationHandle> SubmitAsync(
        OperationRequest request,
        OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return SubmitOnceWhileOpenAsync(
            new(request, context, bound => SubmitCoreAsync(request, bound, proposalOnly: false, cancellationToken)),
            cancellationToken);
    }

    public Task<OperationHandle> ProposeAsync(
        OperationRequest request,
        OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return SubmitOnceWhileOpenAsync(
            // The proposal path binds the request hash itself, from the caller's own context.
            new(request, context, _ => SubmitCoreAsync(request, context, proposalOnly: true, cancellationToken)),
            cancellationToken);
    }

    private async Task<OperationHandle> SubmitCoreAsync(
        OperationRequest request,
        OperationPolicyContext context,
        bool proposalOnly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (proposalOnly && (request.DryRun || context.ApprovedProposalId is not null || context.ApprovedPlanHash is not null
            || string.IsNullOrWhiteSpace(context.PrincipalId)))
        {
            throw new ArgumentException("Proposal submission requires an authenticated original principal, no replay proof and no dry run.");
        }

        OperationDescriptor? proposalDescriptor = null;
        if (proposalOnly)
        {
            if (context.OperationInstanceId is not null || context.ProposalId is not null || context.AuditId is not null
                || request.GatewayRequest is not null || request.VerifiedCommittedSinkPublication is not null)
                throw new ArgumentException("Proposal submission cannot adopt an existing invocation or compatibility execution context.");
            request = request with
            {
                Parameters = new Dictionary<string, string?>(request.Parameters, StringComparer.Ordinal),
                Fields = request.Fields.ToArray(),
                SecretParameters = new Dictionary<string, OperationSecretReference>(request.SecretParameters, StringComparer.Ordinal),
            };
            context = BindProposalSubmissionIdentity(request, context);
        }

        // A descriptor can remain discoverable while its secret-aware actuator is deliberately
        // withheld. Such a submission must not create a handle or approval proposal at all,
        // because both are durable records of an operation that can never legitimately run.
        // Every other unregistered operation keeps its existing failed-handle contract below.
        if (AdminMcpOperationExclusions.RequiresSecretAwareRuntime(request.OperationId) &&
            !_executors.ContainsKey(request.OperationId))
        {
            throw new OperationUnavailableException(
                request.OperationId,
                $"Operation '{request.OperationId}' handles one-time secret material and has no "
                + "secret-aware executor composed in this runtime.");
        }

        context = BindProvisioningRoot(request, context);
        var createdAt = _clock.GetUtcNow();
        OperationHandle envelope;
        var invocationContext = context;

        // A scope-governed bearer is constrained on EVERY submission, not only on approved
        // replay: read-only operations execute directly and never reach the replay branch, so
        // enforcing there alone let a discover/create-only bearer invoke sensitive inventories.
        if (OperationScopeMapping.ExceedsScopeAuthority(request, context))
        {
            return await RecordDenialAsync(new OperationHandle
            {
                OperationInstanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}",
                OperationId = request.OperationId,
                CorrelationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}",
                Status = OperationHandleStatus.Denied,
                PolicyDecision = PolicyDecisionKind.Deny,
                AuthorizationOutcome = OperationAuthorizationOutcomes.ScopeDeniedBeforeAcceptance,
                RootProvisioningOperationId = context.RootProvisioningOperationId,
                CreatedAt = createdAt,
                UpdatedAt = _clock.GetUtcNow(),
                Reason = string.IsNullOrWhiteSpace(context.ApprovedProposalId)
                    ? "Operation exceeds the caller's OAuth scope authority."
                    : "Approved replay operation exceeds the sealed OAuth scope authority.",
            }, context, cancellationToken).ConfigureAwait(false);
        }

        if (proposalOnly)
        {
            // Preserve the ordinary pre-acceptance scope refusal before resolving the
            // selected descriptor. Nongated operations still cannot enter acceptance.
            proposalDescriptor = await _catalog.GetDescriptorAsync(request.OperationId, cancellationToken).ConfigureAwait(false)
                ?? throw new OperationNotFoundException(request.OperationId);
            if (proposalDescriptor.ApprovalModel != OperationApprovalModel.OperatorGate)
                throw new ArgumentException("Proposal submission requires an operator-gated descriptor.");
        }

        string? acceptanceAuditId;
        if (!string.IsNullOrWhiteSpace(context.ApprovedProposalId))
        {
            if (string.IsNullOrWhiteSpace(context.OperationInstanceId) ||
                string.IsNullOrWhiteSpace(context.ApprovedPlanHash) ||
                _approvalReplayVerifier is null ||
                !await _approvalReplayVerifier.VerifyAsync(
                        context.ApprovedProposalId,
                        context.OperationInstanceId,
                        context.ApprovedPlanHash,
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                return new OperationHandle
                {
                    OperationInstanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}",
                    OperationId = request.OperationId,
                    CorrelationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}",
                    Status = OperationHandleStatus.Failed,
                    RootProvisioningOperationId = context.RootProvisioningOperationId,
                    CreatedAt = createdAt,
                    UpdatedAt = _clock.GetUtcNow(),
                    Reason = "Approved replay proof did not match the durable proposal authority.",
                };
            }

            var existing = await _instanceStore
                .GetAsync(context.OperationInstanceId, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null || string.IsNullOrWhiteSpace(existing.AuditId))
            {
                return new OperationHandle
                {
                    OperationInstanceId = context.OperationInstanceId,
                    OperationId = request.OperationId,
                    CorrelationId = string.IsNullOrWhiteSpace(context.CorrelationId)
                        ? $"corr-{Guid.NewGuid():N}"
                        : context.CorrelationId,
                    Status = OperationHandleStatus.Failed,
                    RootProvisioningOperationId = context.RootProvisioningOperationId,
                    CreatedAt = createdAt,
                    UpdatedAt = _clock.GetUtcNow(),
                    Reason = "Approved replay could not resolve the original durable operation instance.",
                };
            }

            if (BuildReplayRejection(existing, request, context) is { } rejection)
            {
                return rejection;
            }

            try
            {
                RootProvisioningOperationIds.RejectRelabel(
                    existing.RootProvisioningOperationId,
                    context.RootProvisioningOperationId);
            }
            catch (ResourceConflictException ex)
            {
                return existing with
                {
                    Status = OperationHandleStatus.Failed,
                    UpdatedAt = _clock.GetUtcNow(),
                    Reason = ex.Message,
                    Result = new OperationResultSummary
                    {
                        Summary = ex.Message,
                        Details = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["statusCode"] = "409",
                            ["errorKind"] = "conflict",
                        },
                    },
                };
            }

            acceptanceAuditId = existing.AuditId;
            envelope = existing with
            {
                Status = OperationHandleStatus.Accepted,
                UpdatedAt = _clock.GetUtcNow(),
                AuthorizationOutcome = invocationContext.AuthorizationOutcome,
            };
            if (!await _instanceStore.TrySetAsync(envelope, existing.Version, cancellationToken).ConfigureAwait(false))
            {
                return existing with
                {
                    Status = OperationHandleStatus.Failed,
                    UpdatedAt = _clock.GetUtcNow(),
                    Reason = "Approved replay could not claim the original operation instance due to a concurrent transition.",
                };
            }
            invocationContext = context with
            {
                OperationInstanceId = envelope.OperationInstanceId,
                CorrelationId = envelope.CorrelationId,
                AuditId = acceptanceAuditId,
                ProposalId = context.ApprovedProposalId,
            };
            createdAt = envelope.CreatedAt;
        }
        else
        {
            envelope = await _envelopeFactory
                .CreateAcceptedAsync(request.OperationId, context, cancellationToken)
                .ConfigureAwait(false);
            // A durable idempotency lookup may return the already-routed invocation. Only a
            // newly accepted (or explicitly reset pre-actuation cancellation) envelope may
            // proceed to validation/policy/actuation; the retry touch audit was already written
            // by the factory.
            if (envelope.Status != OperationHandleStatus.Accepted)
            {
                return envelope;
            }

            invocationContext = context with
            {
                OperationInstanceId = envelope.OperationInstanceId,
                CorrelationId = envelope.CorrelationId,
                AuditId = envelope.AuditId,
                ProposalId = envelope.ProposalId,
            };
            acceptanceAuditId = envelope.AuditId;
            createdAt = envelope.CreatedAt;
        }

        var operationInstanceId = envelope.OperationInstanceId;
        var correlationId = envelope.CorrelationId;

        OperationDescriptor descriptor;
        IOperationExecutor executor;
        OperationValidation validation;
        try
        {
            descriptor = proposalDescriptor ?? await _catalog.GetDescriptorAsync(request.OperationId, cancellationToken).ConfigureAwait(false)
                ?? throw new OperationNotFoundException(request.OperationId);
            executor = ResolveExecutor(request.OperationId);
            if (executor is IOperationRequestPreparer preparer)
            {
                var prepared = await preparer.PrepareAsync(request, invocationContext, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(prepared.OperationId, request.OperationId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Request preparation cannot change the operation identity.");
                }
                request = prepared;
            }
            validation = await executor.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await PersistPreActuationCancellationAsync(envelope, invocationContext).ConfigureAwait(false);
            throw;
        }
        catch (OperationNotFoundException)
        {
            return await PersistFailureAsync(
                    new(envelope, invocationContext),
                    $"No executor is registered for operation '{request.OperationId}'.",
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _faultLog.Record(envelope, "validation", ex);
            return await PersistFailureAsync(
                    new(envelope, invocationContext),
                    $"Operation validation failed ({ex.GetType().Name}).",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (!validation.IsValid)
        {
            // A blocking validation verdict is terminal and never reaches policy routing, so it
            // must be able to carry its own taxonomy: without it every pre-policy rejection is
            // indistinguishable from an internal fault at the caller-facing surface.
            return await PersistFailureAsync(
                    new(envelope, invocationContext),
                    string.Join(" ", validation.Messages),
                    cancellationToken,
                    validation.ErrorKind)
                .ConfigureAwait(false);
        }

        PolicyDecision decision;
        try
        {
            decision = await EvaluateSubmissionDecisionAsync(descriptor, request, invocationContext, cancellationToken)
                .ConfigureAwait(false);
            if (proposalOnly)
            {
                decision = RequireProposalApproval(decision);
            }
            envelope = envelope with
            {
                OperationId = descriptor.OperationId,
                PolicyDecision = decision.Kind,
                UpdatedAt = _clock.GetUtcNow(),
            };
            await _instanceStore.SetAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await PersistPreActuationCancellationAsync(envelope, invocationContext).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _faultLog.Record(envelope, "policy evaluation", ex);
            return await PersistFailureAsync(
                    new(envelope, invocationContext),
                    $"Operation policy evaluation or evidence persistence failed ({ex.GetType().Name}).",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (decision.Kind != PolicyDecisionKind.Allow)
        {
            try
            {
                var decided = await BuildDecisionHandleAsync(
                        descriptor,
                        validation.ApprovalPlan is null || request.GatewayRequest is null
                            ? request
                            : request with
                            {
                                GatewayRequest = request.GatewayRequest with
                                {
                                    Plan = validation.ApprovalPlan,
                                    ExecutionPayload = validation.ApprovalPlan.ExecutionPayload
                                        ?? request.GatewayRequest.ExecutionPayload,
                                },
                            },
                        invocationContext,
                        decision,
                        createdAt,
                        cancellationToken)
                    .ConfigureAwait(false);
                var projected = decided with
                {
                    AuditId = decided.AuditId ?? acceptanceAuditId,
                    EvidenceRefs = OperationEnvelopeFactory.PreserveRequestBinding(envelope, decided.EvidenceRefs),
                };
                projected = projected.Status switch
                {
                    OperationHandleStatus.Denied => await RecordDenialAsync(projected, invocationContext, cancellationToken).ConfigureAwait(false),
                    OperationHandleStatus.Failed => await RecordFailureAsync(new(projected, invocationContext)).ConfigureAwait(false),
                    _ => projected,
                };
                return projected.Status == OperationHandleStatus.RequiresApproval
                    ? await PersistApprovalDecisionAsync(projected).ConfigureAwait(false)
                    : await PersistAsync(projected, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await PersistPreActuationCancellationAsync(envelope, invocationContext).ConfigureAwait(false);
                throw;
            }
            catch (CapabilityUnavailableException)
            {
                // The approval lane needs a capability this host never composed (the durable
                // proposal control plane). Record the failed envelope, then keep
                // the structured dependency receipt so REST and MCP refuse with the typed
                // capability-unavailable outcome rather than a generic failed handle.
                await PersistFailureAsync(
                        new(envelope, invocationContext),
                        "Operation approval requires an unavailable capability.",
                        cancellationToken)
                    .ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _faultLog.Record(envelope, "decision routing", ex);
                return await PersistFailureAsync(
                        new(envelope, invocationContext),
                        $"Operation decision routing failed ({ex.GetType().Name}).",
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        OperationHandle executed;
        if (request.DryRun && !descriptor.Policy.SupportsDryRun)
        {
            return await PersistFailureAsync(
                    new(envelope, invocationContext),
                    $"Operation '{descriptor.OperationId}' does not support dry-run execution.",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // Only executors that declare a real dry-run route are invoked. A deferred wrapper
        // reports ExecutesDryRun from the actuator it resolves, so the production DI graph
        // still reaches that route. Other SupportsDryRun descriptors keep the synthetic
        // completed result so a dry-run flag cannot actuate them.
        if (request.DryRun && executor is not IOperationDryRunExecutor { ExecutesDryRun: true })
        {
            executed = envelope with
            {
                Status = OperationHandleStatus.Completed,
                UpdatedAt = _clock.GetUtcNow(),
                Reason = "Dry run completed; no actuator was invoked.",
                Result = new OperationResultSummary
                {
                    Summary = "Operation validation completed without actuation.",
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["dryRun"] = bool.TrueString,
                        ["validationStatus"] = validation.Status,
                    },
                },
            };
        }
        else
        {
            var refused = await RefuseRevokedAgentAuthorityAsync(
                    envelope, new AgentActuationTarget(descriptor, request), invocationContext, cancellationToken)
                .ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            try
            {
                executed = await executor.SubmitAsync(request, invocationContext, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                RecordActuationTimeout(envelope, ex, cancellationToken);
                executed = envelope with
                {
                    Status = OperationHandleStatus.Indeterminate,
                    UpdatedAt = _clock.GetUtcNow(),
                    Reason = "Actuation was canceled after it began; side effects may have committed.",
                };
            }
            catch (CapabilityUnavailableException)
            {
                // A frozen host refuses a large layer publish. Record the
                // failed envelope, then keep the structured dependency receipt so the operations
                // endpoint can answer the typed 503 instead of a generic failed handle.
                await PersistFailureAsync(
                        new(envelope, invocationContext),
                        "Operation actuation requires an unavailable capability.",
                        cancellationToken)
                    .ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _faultLog.Record(envelope, "actuation", ex);
                return await PersistFailureAsync(
                        new(envelope, invocationContext),
                        $"Operation actuation failed ({ex.GetType().Name}).",
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (executed.RootProvisioningOperationId is not null &&
            !string.Equals(
                executed.RootProvisioningOperationId,
                envelope.RootProvisioningOperationId,
                StringComparison.Ordinal))
        {
            return await PersistFailureAsync(
                    new(envelope, invocationContext),
                    "The actuation substituted a different provisioning root.",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var completed = executed with
        {
            OperationInstanceId = operationInstanceId,
            OperationId = descriptor.OperationId,
            TenantId = envelope.TenantId,
            SubmittedBy = envelope.SubmittedBy,
            CorrelationId = correlationId,
            AuditId = acceptanceAuditId,
            // Actuators return execution results, not approval authority. Retain the
            // verified replay's durable proposal join across completion and retries.
            ProposalId = string.IsNullOrWhiteSpace(invocationContext.ApprovedProposalId)
                ? envelope.ProposalId ?? executed.ProposalId
                : invocationContext.ApprovedProposalId,
            CreatedAt = createdAt,
            UpdatedAt = _clock.GetUtcNow(),
            AuthorizationOutcome = invocationContext.AuthorizationOutcome,
            PolicyDecision = PolicyDecisionKind.Allow,
            RootProvisioningOperationId = envelope.RootProvisioningOperationId,
            EvidenceRefs = OperationEnvelopeFactory.PreserveRequestBinding(envelope, executed.EvidenceRefs),
        };
        string? terminalAuditId;
        using var terminalAuditTimeout = new CancellationTokenSource(PostActuationPersistenceTimeout);
        try
        {
            var auditAction = completed.Status is OperationHandleStatus.Queued or OperationHandleStatus.Running
                ? "operation.submitted"
                : "operation.completed";
            var auditOutcome = completed.Status is OperationHandleStatus.Completed
                or OperationHandleStatus.Queued
                or OperationHandleStatus.Running
                    ? AuditOutcome.Success
                    : AuditOutcome.Failure;
            terminalAuditId = await WriteAuditAsync(
                    completed,
                    invocationContext,
                    auditAction,
                    auditOutcome,
                    terminalAuditTimeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            _faultLog.Record(completed, "terminal audit", ex);
            terminalAuditId = null;
            completed = completed with
            {
                Reason = "Actuation returned, but terminal audit evidence timed out.",
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _faultLog.Record(completed, "terminal audit", ex);
            terminalAuditId = null;
            completed = completed with
            {
                Reason = $"Actuation returned, but terminal audit evidence failed ({ex.GetType().Name}).",
            };
        }
        if (string.IsNullOrWhiteSpace(terminalAuditId))
        {
            completed = completed with
            {
                Status = OperationHandleStatus.Indeterminate,
                Reason = "Actuation returned, but terminal audit evidence could not be persisted.",
                UpdatedAt = _clock.GetUtcNow(),
            };
        }

        using var terminalPersistenceTimeout = new CancellationTokenSource(PostActuationPersistenceTimeout);
        try
        {
            return await PersistAsync(completed, terminalPersistenceTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            _faultLog.Record(completed, "terminal persistence", ex);
            return completed with
            {
                Status = OperationHandleStatus.Indeterminate,
                UpdatedAt = _clock.GetUtcNow(),
                Reason = "Actuation returned, but terminal envelope persistence timed out.",
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _faultLog.Record(completed, "terminal persistence", ex);
            return completed with
            {
                Status = OperationHandleStatus.Indeterminate,
                UpdatedAt = _clock.GetUtcNow(),
                Reason = $"Actuation returned, but the terminal envelope could not be persisted ({ex.GetType().Name}).",
            };
        }
    }

    private void RecordActuationTimeout(OperationHandle envelope, OperationCanceledException exception, CancellationToken caller)
    {
        if (!caller.IsCancellationRequested)
        {
            _faultLog.Record(envelope, "actuation", exception);
        }
    }

    private async Task<OperationHandle> PersistFailureAsync(
        RefusedInvocation invocation,
        string reason,
        CancellationToken cancellationToken,
        string? errorKind = null)
    {
        var envelope = invocation.Envelope;
        var failed = MarkInstanceDurability(envelope) with
        {
            Status = OperationHandleStatus.Failed,
            UpdatedAt = _clock.GetUtcNow(),
            Reason = reason,
            Result = string.IsNullOrWhiteSpace(errorKind) ? envelope.Result : ErrorKindResult(reason, errorKind),
        };
        failed = await RecordFailureAsync(invocation with { Envelope = failed }).ConfigureAwait(false);
        try
        {
            await _instanceStore.SetAsync(failed, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _faultLog.Record(failed, "failure persistence", ex);
            return failed with
            {
                Reason = $"{reason} The failure envelope could not be durably persisted ({ex.GetType().Name}).",
            };
        }

        return failed;
    }

    private static OperationResultSummary ErrorKindResult(string reason, string errorKind) => new()
    {
        Summary = reason,
        Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["errorKind"] = errorKind },
    };

    private sealed record RefusedInvocation(OperationHandle Envelope, OperationPolicyContext Context);

    // The refusal stands even when it cannot be audited, so the caller still learns why the operation did not run.
    private async Task<OperationHandle> RecordFailureAsync(RefusedInvocation invocation)
    {
        using var timeout = new CancellationTokenSource(PostActuationPersistenceTimeout);
        try
        {
            var auditId = await WriteAuditAsync(
                    invocation.Envelope, invocation.Context, "operation.failed", AuditOutcome.Failure, timeout.Token)
                .ConfigureAwait(false);
            return invocation.Envelope with { AuditId = auditId ?? invocation.Envelope.AuditId };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return invocation.Envelope;
        }
    }

    // A refusal is audited even when no operation row is accepted, so every denial stays attributable.
    private async Task<OperationHandle> RecordDenialAsync(
        OperationHandle denied,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        var auditId = await WriteAuditAsync(denied, context, "operation.denied", AuditOutcome.Denied, cancellationToken)
            .ConfigureAwait(false);
        return denied with { AuditId = auditId };
    }

    private async Task PersistPreActuationCancellationAsync(
        OperationHandle envelope,
        OperationPolicyContext invocationContext)
    {
        var cancelled = envelope with
        {
            Status = OperationHandleStatus.Cancelled,
            UpdatedAt = _clock.GetUtcNow(),
            Reason = "Operation was canceled before actuation began; no side effect occurred.",
        };
        using var timeout = new CancellationTokenSource(PostActuationPersistenceTimeout);
        try
        {
            var auditId = await WriteAuditAsync(
                    cancelled,
                    invocationContext with
                    {
                        OperationInstanceId = cancelled.OperationInstanceId,
                        CorrelationId = cancelled.CorrelationId,
                        AuthorizationOutcome = cancelled.AuthorizationOutcome,
                    },
                    "operation.cancelled",
                    AuditOutcome.Failure,
                    timeout.Token)
                .ConfigureAwait(false);
            await _instanceStore.SetAsync(
                    cancelled with { AuditId = auditId ?? cancelled.AuditId },
                    timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _faultLog.Record(cancelled, "cancellation persistence", ex);
            // Cancellation must still propagate. The bounded compensation is best-effort when
            // durable infrastructure itself is unavailable and cannot extend request lifetime.
        }
    }

    private async Task<OperationHandle> PersistAsync(
        OperationHandle envelope,
        CancellationToken cancellationToken)
    {
        envelope = MarkInstanceDurability(envelope);
        await _instanceStore.SetAsync(envelope, cancellationToken).ConfigureAwait(false);
        return await _instanceStore.GetAsync(envelope.OperationInstanceId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The persisted operation instance could not be reloaded.");
    }

    private OperationHandle? BuildReplayRejection(
        OperationHandle existing,
        OperationRequest request,
        OperationPolicyContext context)
        => ValidateReplayHandle(existing, request, context) is { } replayError
            ? existing with
            {
                Status = OperationHandleStatus.Failed,
                UpdatedAt = _clock.GetUtcNow(),
                Reason = replayError,
            }
            : null;

    private static string? ValidateReplayHandle(
        OperationHandle existing,
        OperationRequest request,
        OperationPolicyContext context)
    {
        if (request.DryRun) return "Approved replay cannot execute as a dry run.";
        if (existing.Status != OperationHandleStatus.RequiresApproval) return "Approved replay requires an operation instance awaiting approval.";
        if (!string.Equals(existing.OperationId, request.OperationId, StringComparison.Ordinal)) return "Approved replay operation does not match the original operation instance.";
        if (!string.Equals(NormalizeOptional(existing.TenantId), NormalizeOptional(context.TenantId), StringComparison.Ordinal)) return "Approved replay tenant does not match the original operation instance.";
        if (existing.ProposalId is not null && !string.Equals(existing.ProposalId, context.ApprovedProposalId, StringComparison.Ordinal)) return "Approved replay proposal does not match the original operation instance.";
        return null;
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private async Task<OperationHandle> PersistApprovalDecisionAsync(OperationHandle approval)
    {
        using var persistenceTimeout = new CancellationTokenSource(PostActuationPersistenceTimeout);
        var current = await _instanceStore.GetAsync(approval.OperationInstanceId, persistenceTimeout.Token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The accepted operation instance disappeared before approval persistence.");
        if (IsTerminal(current.Status))
        {
            return current;
        }

        if (await _instanceStore.TrySetAsync(approval, current.Version, persistenceTimeout.Token).ConfigureAwait(false))
        {
            return approval with { Version = current.Version + 1 };
        }

        var winner = await _instanceStore.GetAsync(approval.OperationInstanceId, persistenceTimeout.Token).ConfigureAwait(false);
        if (winner is not null && IsTerminal(winner.Status))
        {
            return winner;
        }

        throw new InvalidOperationException(
            "The approval transition was refused because the operation instance version changed.");
    }

    private bool IsNonDurableInstance(string? operationInstanceId)
        => _instanceStore is NonDurableDirectOperationInstanceStore direct
            && direct.IsNonDurable(operationInstanceId);

    private OperationHandle MarkInstanceDurability(OperationHandle envelope)
        => !IsNonDurableInstance(envelope.OperationInstanceId)
            || envelope.EvidenceRefs.Contains(NonDurableDirectOperationInstanceStore.NonDurableEvidenceRef, StringComparer.Ordinal)
                ? envelope
                : envelope with
                {
                    EvidenceRefs = [.. envelope.EvidenceRefs, NonDurableDirectOperationInstanceStore.NonDurableEvidenceRef],
                };

    private static string HashRequest(OperationRequest request, OperationPolicyContext context)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject(); writer.WriteString("mode", "operator-proposal-v1");
            writer.WriteString("actor", context.PrincipalId); writer.WriteString("tenant", context.TenantId);
            writer.WriteString("schema", context.SchemaName); writer.WriteString("operation", request.OperationId);
            writer.WriteString("connection", request.ConnectionId); writer.WriteString("service", request.ServiceName);
            writer.WriteString("adapterBinding", context.IdempotencyRequestHash);
            writer.WriteStartObject("parameters");
            foreach (var pair in request.Parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)) writer.WriteString(pair.Key, pair.Value);
            writer.WriteEndObject(); writer.WriteStartArray("fields");
            foreach (var field in request.Fields) writer.WriteStringValue(field);
            writer.WriteEndArray(); writer.WriteStartObject("secretReferences");
            foreach (var pair in request.SecretParameters.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteStartArray(pair.Key); writer.WriteStringValue(pair.Value.Name);
                writer.WriteStringValue(pair.Value.ReferenceId); writer.WriteEndArray();
            }
            writer.WriteEndObject();
            if (request.GatewayRequest is { } gateway)
            {
                writer.WriteStartArray("gateway"); writer.WriteStringValue(gateway.Kind.ToString());
                writer.WriteStringValue(gateway.OperationId); writer.WriteStringValue(gateway.ActionDiscriminator);
                writer.WriteStringValue(gateway.Reason); writer.WriteStringValue(gateway.ExecutionPayload);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static OperationPolicyContext BindProposalSubmissionIdentity(OperationRequest request, OperationPolicyContext context)
    {
        var requestHash = HashRequest(request, context);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray(); writer.WriteStringValue("operator-proposal-v1");
            writer.WriteStringValue(context.PrincipalId); writer.WriteStringValue(context.TenantId);
            writer.WriteStringValue(context.IdempotencyKey); writer.WriteEndArray();
        }
        return context with
        {
            IdempotencyKey = context.IdempotencyKey is null ? null : "proposal-" + Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan)),
            IdempotencyRequestHash = requestHash,
        };
    }

    private static bool IsTerminal(OperationHandleStatus status)
        => status is OperationHandleStatus.Completed
            or OperationHandleStatus.Denied
            or OperationHandleStatus.DryRunRequired
            or OperationHandleStatus.Rejected
            or OperationHandleStatus.Cancelled
            or OperationHandleStatus.Failed
            or OperationHandleStatus.Indeterminate;

    private Task<string?> WriteAuditAsync(
        OperationHandle envelope,
        OperationPolicyContext context,
        string action,
        AuditOutcome outcome,
        CancellationToken cancellationToken)
        => _auditLog.RecordAsync(new AuditEvent
        {
            Timestamp = _clock.GetUtcNow(),
            EventType = AuditEventType.AdminAction,
            Actor = context.PrincipalId ?? AuditEvent.AnonymousActor,
            ActorType = OperationAuditActor.ResolveType(context),
            ActorAgent = OperationAuditActor.ResolveAgent(context),
            ResourceType = "operation_instance",
            ResourceId = envelope.OperationInstanceId,
            Action = action,
            Outcome = outcome,
            CorrelationId = envelope.CorrelationId,
            Details = IsNonDurableInstance(envelope.OperationInstanceId)
                ? $"operationId={envelope.OperationId};status={envelope.Status};instanceRecord=non-durable"
                : $"operationId={envelope.OperationId};status={envelope.Status}",
        }, cancellationToken);

    private static OperationPolicyContext BindProvisioningRoot(OperationRequest request, OperationPolicyContext context)
    {
        var root = RootProvisioningOperationIds.PreferCanonical(
            context.RootProvisioningOperationId,
            request.GatewayRequest?.RootProvisioningOperationId,
            RootProvisioningOperationIds.FromParameters(request.Parameters));
        return string.Equals(root, context.RootProvisioningOperationId, StringComparison.Ordinal)
            ? context
            : context with { RootProvisioningOperationId = root };
    }

    private IOperationExecutor ResolveExecutor(string operationId)
        => _executors.TryGetValue(operationId, out var executor)
            ? executor
            : throw new OperationNotFoundException(operationId);

    private async Task<OperationHandle> BuildDecisionHandleAsync(
        OperationDescriptor descriptor,
        OperationRequest request,
        OperationPolicyContext context,
        PolicyDecision decision,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        // Map each non-Allow decision onto its own structured handle status. Deny and
        // DryRunFirst are distinct terminal outcomes (no side effect occurred), separate
        // from RequireApproval which routes to the approval lane.
        var status = decision.Kind switch
        {
            PolicyDecisionKind.RequireApproval => OperationHandleStatus.RequiresApproval,
            PolicyDecisionKind.DryRunFirst => OperationHandleStatus.DryRunRequired,
            PolicyDecisionKind.Deny => OperationHandleStatus.Denied,
            _ => OperationHandleStatus.Failed
        };

        string? proposalId = null;
        string? auditId = null;
        var reason = decision.Reason ?? decision.Kind.ToString();

        if (decision.Kind == PolicyDecisionKind.RequireApproval)
        {
            if (_approvalBridge is null)
            {
                status = OperationHandleStatus.Failed;
                reason = "Approval is required, but durable proposal infrastructure is unavailable.";
            }
            else
            {
                var approval = await _approvalBridge
                    .CreateProposalAsync(descriptor, request, context, decision, cancellationToken)
                    .ConfigureAwait(false);
                if (!approval.IsDurable ||
                    string.IsNullOrWhiteSpace(approval.ProposalId) ||
                    string.IsNullOrWhiteSpace(approval.AuditId))
                {
                    status = approval.IsDenied ? OperationHandleStatus.Denied : OperationHandleStatus.Failed;
                    reason = approval.Reason
                        ?? "Approval is required, but durable proposal or audit persistence failed.";
                }
                else
                {
                    proposalId = approval.ProposalId;
                    auditId = approval.AuditId;
                    reason = approval.Reason ?? reason;
                }
            }
        }

        return new OperationHandle
        {
            OperationInstanceId = context.OperationInstanceId
                ?? throw new InvalidOperationException("The canonical operation instance id was not assigned."),
            OperationId = descriptor.OperationId,
            TenantId = context.TenantId,
            SubmittedBy = context.PrincipalId,
            CorrelationId = context.CorrelationId
                ?? throw new InvalidOperationException("The canonical correlation id was not assigned."),
            Status = status,
            ProposalId = proposalId,
            AuditId = auditId,
            CreatedAt = createdAt,
            UpdatedAt = _clock.GetUtcNow(),
            AuthorizationOutcome = context.AuthorizationOutcome,
            PolicyDecision = decision.Kind,
            RootProvisioningOperationId = context.RootProvisioningOperationId,

            // Only RequireApproval routes to an approval lane; Deny/DryRunFirst carry none.
            ApprovalLane = decision.Kind == PolicyDecisionKind.RequireApproval
                ? decision.ApprovalLane
                : null,
            Reason = reason,
        };
    }
}

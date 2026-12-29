// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.ControlPlane;
using Honua.Server.Features.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using LegacyExecutor = Honua.Core.Features.ControlPlane.Abstractions.IOperationExecutor;
using TypedExecutor = Honua.Core.Features.Operations.Abstractions.IOperationExecutor;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

internal static class CanonicalOperationGatewayTestComposition
{
    internal static LegacyExecutor PlanningOnly(Honua.Core.Features.Guardrails.Domain.OperationClass operationClass)
        => new PlanningOnlyExecutor(operationClass);

    internal static OperationGateway Build(
        IOperationProposalStore proposalStore,
        IGuardrailLadder ladder,
        IEnumerable<LegacyExecutor> actuators,
        Action<IServiceCollection>? configure = null,
        IProposalNotifier? notifier = null)
    {
        var actuatorArray = actuators.ToArray();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAuditLog, TestAuditLog>();
        services.AddSingleton<IOperationHumanApprovalVerifier, StateMachineHumanApprovalVerifier>();

        var bridge = new ForwardingApprovalBridge();
        var legacyInstances = new LegacyProposalTestOperationInstanceStore(proposalStore);
        // Legacy proposal fixtures predate operation-instance identity. This explicit
        // test-only store supplies the migrated approval envelope so those tests can
        // continue exercising gateway state transitions; production replay remains
        // fail-closed when the original durable instance is absent.
        services.AddSingleton<IOperationInstanceStore>(legacyInstances);
        configure?.Invoke(services);
        var typedActuators = actuatorArray
            .Select(actuator => (TypedExecutor)new LegacyGatewayOperationAdapter(actuator))
            .ToArray();
        var catalog = new OperationCatalog(
            [new ServerOperationDescriptorProvider(actuatorArray)],
            TimeProvider.System);
        var policy = new CanonicalOperationPolicyDecisionPoint(
            new CanonicalOperationPolicyConfiguration(Options.Create(new OperationPolicyOptions())),
            ladder);
        services.AddSingleton<IOperationInvoker>(provider =>
        {
            var instanceStore = provider.GetRequiredService<IOperationInstanceStore>();
            var dispatcher = new OperationDispatcher(
                catalog,
                typedActuators,
                policy,
                TimeProvider.System,
                bridge,
                instanceStore,
                provider.GetRequiredService<IAuditLog>(),
                guards: new OperationActuationGuards
                {
                    ApprovalReplayVerifier = new OperationApprovalReplayVerifier(proposalStore),
                    AgentAuthorityStore = provider.GetService<IAgentAuthorityStore>(),
                });
            return ReferenceEquals(instanceStore, legacyInstances)
                ? new LegacyApprovalInvoker(dispatcher, proposalStore, legacyInstances)
                : dispatcher;
        });

        var provider = services.BuildServiceProvider();
        var gateway = new OperationGateway(
            ladder,
            proposalStore,
            provider.GetRequiredService<IServiceScopeFactory>(),
            notifier ?? new NullProposalNotifier(),
            NullLogger<OperationGateway>.Instance,
            proposerKeyAuthority: provider.GetService<OperationProposerApiKeyAuthority>(),
            humanApprovalVerifier: provider.GetRequiredService<IOperationHumanApprovalVerifier>());
        bridge.Gateway = gateway;
        return gateway;
    }

    internal static OperationProposal WithVersionedInitiation(OperationProposal proposal)
    {
        var policy = proposal.GuardrailDecision ?? new GuardrailDecision(
            GuardrailTier.RequiresApproval, proposal.Kind,
            Honua.Core.Features.Licensing.Domain.HonuaEdition.Community, "state-machine-fixture");
        return proposal with
        {
            GuardrailDecision = policy,
            Initiation = new OperationInitiationEvidence
            {
                Version = OperationInitiationEvidence.CurrentVersion,
                Kind = OperationInitiationKind.Unknown,
                Channel = OperationInitiationChannel.Unknown,
                PrincipalId = proposal.RequestedBy,
                TenantId = proposal.TenantId,
                PlanHash = proposal.SealedPlanHash!,
                PolicyRevision = OperationGateway.ComputePolicyRevision(policy),
                AcceptedAt = proposal.CreatedAt,
            }
        };
    }

    internal sealed class StateMachineHumanApprovalVerifier : IOperationHumanApprovalVerifier
    {
        public Task<OperationHumanApprovalEvidence> VerifyAsync(
            OperationProposal proposal, OperationProposalApprovalContext approval, CancellationToken cancellationToken = default)
        {
            if (proposal.Initiation is null) throw new InvalidOperationException("The state-machine fixture requires versioned initiation.");
            return Task.FromResult(new OperationHumanApprovalEvidence
            {
                Version = OperationHumanApprovalEvidence.CurrentVersion,
                ActorId = approval.ApprovedBy,
                Channel = OperationHumanApprovalEvidence.InteractiveOidcChannel,
                SessionReference = new string('a', 64),
                CapabilityReference = new string('b', 64),
                PlanHash = proposal.SealedPlanHash!,
                InitiationDigest = OperationHumanApprovalAuthority.ComputeInitiationDigest(proposal.Initiation),
                BindingDigest = OperationHumanApprovalAuthority.ComputeBindingDigest(proposal),
                ProposalVersion = proposal.Version,
                ApprovedAt = DateTimeOffset.UtcNow,
            });
        }
    }

    private sealed class ForwardingApprovalBridge : IOperationApprovalBridge
    {
        public OperationGateway? Gateway { get; set; }

        public async Task<OperationApprovalBridgeResult> CreateProposalAsync(
            IOperationDescriptor descriptor,
            OperationRequest request,
            OperationPolicyContext context,
            PolicyDecision decision,
            CancellationToken cancellationToken = default)
        {
            if (Gateway is null || request.GatewayRequest is null)
            {
                return new OperationApprovalBridgeResult
                {
                    IsDurable = false,
                    Reason = "Canonical test proposal runtime is unavailable.",
                };
            }

            var result = await Gateway.CreateApprovalProposalAsync(
                context.OperationInstanceId
                    ?? throw new InvalidOperationException("Canonical test identity is unavailable."),
                request.GatewayRequest with
                {
                    OperationInstanceId = context.OperationInstanceId,
                    CorrelationId = context.CorrelationId,
                },
                cancellationToken);
            return new OperationApprovalBridgeResult
            {
                IsDurable = result.Outcome == OperationGatewayOutcome.ProposalCreated,
                ProposalId = result.ProposalId,
                AuditId = result.AuditId,
                Reason = result.Message,
            };
        }
    }

    private sealed class TestAuditLog : IAuditLog
    {
        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>($"audit-test-{Guid.NewGuid():N}");
    }

    private sealed class LegacyApprovalInvoker(
        OperationDispatcher inner,
        IOperationProposalStore proposalStore,
        LegacyProposalTestOperationInstanceStore instances) : IOperationInvoker, IOperationProposalSubmitter
    {
        public Task<OperationValidation> ValidateAsync(
            OperationRequest request,
            CancellationToken cancellationToken = default)
            => inner.ValidateAsync(request, cancellationToken);

        public async Task<OperationHandle> SubmitAsync(
            OperationRequest request,
            OperationPolicyContext context,
            CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(context.ApprovedProposalId))
            {
                var proposal = await proposalStore
                    .GetAsync(context.ApprovedProposalId, cancellationToken)
                    .ConfigureAwait(false);
                instances.Remember(proposal);
            }

            return await inner.SubmitAsync(request, context, cancellationToken).ConfigureAwait(false);
        }

        public Task<OperationHandle> ProposeAsync(
            OperationRequest request,
            OperationPolicyContext context,
            CancellationToken cancellationToken = default)
            => inner.ProposeAsync(request, context, cancellationToken);
    }

    private sealed class LegacyProposalTestOperationInstanceStore(
        IOperationProposalStore proposalStore) : IOperationInstanceStore
    {
        private readonly VolatileOperationInstanceStore _inner = new();
        private readonly ConcurrentDictionary<string, OperationProposal> _proposalsByInstanceId = new(StringComparer.Ordinal);

        public void Remember(OperationProposal? proposal)
        {
            if (proposal?.Audit.OperationInstanceId is { Length: > 0 } instanceId)
            {
                _proposalsByInstanceId[instanceId] = proposal;
            }
        }

        public Task<bool> TryCreateAsync(
            OperationHandle envelope,
            CancellationToken cancellationToken = default)
            => _inner.TryCreateAsync(envelope, cancellationToken);

        public Task SetAsync(
            OperationHandle envelope,
            CancellationToken cancellationToken = default)
            => _inner.SetAsync(envelope, cancellationToken);

        public Task<bool> TrySetAsync(
            OperationHandle envelope,
            long expectedVersion,
            CancellationToken cancellationToken = default)
            => _inner.TrySetAsync(envelope, expectedVersion, cancellationToken);

        public async Task<OperationHandle?> GetAsync(
            string operationInstanceId,
            CancellationToken cancellationToken = default)
        {
            var existing = await _inner.GetAsync(operationInstanceId, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            var proposal = await FindProposalAsync(operationInstanceId, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            var migrated = new OperationHandle
            {
                OperationInstanceId = operationInstanceId,
                OperationId = proposal is null
                    ? "test.legacy-approved-proposal"
                    : proposal.OperationId ?? LegacyOperationIds.For(proposal.Kind),
                TenantId = proposal?.TenantId,
                ProposalId = proposal?.ProposalId,
                CorrelationId = proposal?.Audit.CorrelationId ?? $"corr-test-{Guid.NewGuid():N}",
                AuditId = proposal?.Audit.AuditId ?? $"audit-test-{Guid.NewGuid():N}",
                Status = OperationHandleStatus.RequiresApproval,
                CreatedAt = proposal?.CreatedAt ?? now,
                UpdatedAt = now,
            };
            _ = await _inner.TryCreateAsync(migrated, cancellationToken);
            return await _inner.GetAsync(operationInstanceId, cancellationToken);
        }

        private async Task<OperationProposal?> FindProposalAsync(
            string operationInstanceId,
            CancellationToken cancellationToken)
        {
            if (_proposalsByInstanceId.TryGetValue(operationInstanceId, out var remembered))
            {
                return remembered;
            }

            var active = await proposalStore.ListActiveAsync(cancellationToken: cancellationToken);
            if (active is null)
            {
                return null;
            }

            foreach (var candidate in active)
            {
                Remember(candidate);
            }

            _proposalsByInstanceId.TryGetValue(operationInstanceId, out var found);
            return found;
        }
    }

    private sealed class NullProposalNotifier : IProposalNotifier
    {
        public Task NotifyPendingAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task NotifyResolvedAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class PlanningOnlyExecutor(Honua.Core.Features.Guardrails.Domain.OperationClass operationClass)
        : LegacyExecutor
    {
        public Honua.Core.Features.Guardrails.Domain.OperationClass OperationClass => operationClass;

        public Task<OperationProposalPlan?> PlanAsync(
            OperationGatewayRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<OperationProposalPlan?>(new OperationProposalPlan
            {
                Summary = $"{operationClass} proposal",
            });

        public Task<string?> ExecuteAsync(
            OperationGatewayRequest request,
            string? executionPayload,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Planning-only actuator must not execute.");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using NSubstitute;

namespace Honua.Core.Tests.OperationScopes;

public sealed class OperationActorAuditTests
{
    private const string OperationId = "service.publish";
    private const string RefusalReason = "The request is not valid.";
    private const string McpApiKeyActor = "ApiKey:api-key:3f1c2b4a-8d7e-4c55-9a10-6b2e7d9c0f11";

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false, AuditActorType.UserId)]
    [InlineData(true, AuditActorType.UserId)]
    public async Task SubmitAsync_AuthenticatedCallCanceledBeforeActuation_AuditsTheCallerNotAnonymous(
        bool agent, AuditActorType expectedType)
    {
        using var requestCancellation = new CancellationTokenSource();
        var audit = new CapturingAuditLog();
        using var catalog = new OperationCatalog([new StubDescriptorProvider()], TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog,
            [new CancelingDuringValidationExecutor(requestCancellation)],
            new AllowAllPolicyDecisionPoint(),
            TimeProvider.System,
            auditLog: audit);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.SubmitAsync(
            new OperationRequest { OperationId = OperationId },
            new OperationPolicyContext { PrincipalId = McpApiKeyActor, Roles = agent ? ["agent"] : [], AuthorizationOutcome = "authorized" },
            requestCancellation.Token));

        var accepted = Assert.Single(audit.Events, entry => entry.Action == "operation.accepted");
        var cancelled = Assert.Single(audit.Events, entry => entry.Action == "operation.cancelled");
        Assert.Equal(accepted.ResourceId, cancelled.ResourceId);
        foreach (var entry in new[] { accepted, cancelled })
        {
            Assert.Equal(McpApiKeyActor, entry.Actor);
            Assert.NotEqual(AuditEvent.AnonymousActor, entry.Actor);
            Assert.Equal(expectedType, entry.ActorType);
            Assert.Equal(agent ? McpApiKeyActor : null, entry.ActorAgent);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_AgentWithoutRequiredScope_AuditsDenialBeforeAcceptance()
    {
        var audit = new CapturingAuditLog();
        using var catalog = new OperationCatalog([new StubDescriptorProvider()], TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog,
            [], new AllowAllPolicyDecisionPoint(), TimeProvider.System, auditLog: audit);
        var result = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = OperationId },
            new OperationPolicyContext { PrincipalId = McpApiKeyActor, Roles = ["agent"], ScopeGoverned = true });

        Assert.Equal(OperationHandleStatus.Denied, result.Status);
        var denied = Assert.Single(audit.Events);
        Assert.Equal("operation.denied", denied.Action);
        Assert.Equal(McpApiKeyActor, denied.Actor);
        Assert.Equal(AuditActorType.UserId, denied.ActorType);
        Assert.Equal(McpApiKeyActor, denied.ActorAgent);
        Assert.NotNull(result.AuditId);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_AnonymousCallCanceledBeforeActuation_StaysAnonymous()
    {
        using var requestCancellation = new CancellationTokenSource();
        var audit = new CapturingAuditLog();
        var dispatcher = new OperationDispatcher(
            new OperationCatalog([new StubDescriptorProvider()], TimeProvider.System),
            [new CancelingDuringValidationExecutor(requestCancellation)],
            new AllowAllPolicyDecisionPoint(),
            TimeProvider.System,
            auditLog: audit);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.SubmitAsync(
            new OperationRequest { OperationId = OperationId },
            new OperationPolicyContext(),
            requestCancellation.Token));

        var cancelled = Assert.Single(audit.Events, entry => entry.Action == "operation.cancelled");
        Assert.Equal(AuditEvent.AnonymousActor, cancelled.Actor);
        Assert.Equal(AuditActorType.Anonymous, cancelled.ActorType);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("operator")]
    [InlineData("agent")]
    public async Task SubmitAsync_CallThatFailsBeforeActuation_AuditsTheFailureForItsCaller(string role)
    {
        var audit = new CapturingAuditLog();
        using var catalog = new OperationCatalog([new StubDescriptorProvider()], TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog, [new RefusingExecutor()], new AllowAllPolicyDecisionPoint(), TimeProvider.System, auditLog: audit);

        var result = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = OperationId },
            new OperationPolicyContext { PrincipalId = McpApiKeyActor, Roles = [role], AuthorizationOutcome = "authorized" });

        Assert.Equal(OperationHandleStatus.Failed, result.Status);
        var failed = Assert.Single(audit.Events, entry => entry.Action == "operation.failed");
        Assert.Equal(McpApiKeyActor, failed.Actor);
        Assert.Equal(AuditOutcome.Failure, failed.Outcome);
        Assert.Equal(result.OperationInstanceId, failed.ResourceId);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("operator")]
    [InlineData("agent")]
    public async Task SubmitAsync_PolicyDenial_IsAuditedForEveryCaller(string role)
    {
        var audit = new CapturingAuditLog();
        using var catalog = new OperationCatalog([new StubDescriptorProvider()], TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog, [new RefusingExecutor { IsValid = true }], DenyingPolicy(), TimeProvider.System, auditLog: audit);

        var result = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = OperationId },
            new OperationPolicyContext { PrincipalId = McpApiKeyActor, Roles = [role], AuthorizationOutcome = "authorized" });

        Assert.Equal(OperationHandleStatus.Denied, result.Status);
        var denied = Assert.Single(audit.Events, entry => entry.Action == "operation.denied");
        Assert.Equal(McpApiKeyActor, denied.Actor);
        Assert.Equal(AuditOutcome.Denied, denied.Outcome);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_FailureThatCannotBeAudited_StillTellsTheCallerWhy()
    {
        var audit = new CapturingAuditLog { UnavailableFor = "operation.failed" };
        using var catalog = new OperationCatalog([new StubDescriptorProvider()], TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog, [new RefusingExecutor()], new AllowAllPolicyDecisionPoint(), TimeProvider.System, auditLog: audit);

        var result = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = OperationId },
            new OperationPolicyContext { PrincipalId = McpApiKeyActor, AuthorizationOutcome = "authorized" });

        Assert.Equal(OperationHandleStatus.Failed, result.Status);
        Assert.Equal(RefusalReason, result.Reason);
    }

    private static IOperationPolicyDecisionPoint DenyingPolicy()
    {
        var policy = Substitute.For<IOperationPolicyDecisionPoint>();
        policy.EvaluateAsync(null!, null!, null!, CancellationToken.None)
            .ReturnsForAnyArgs(new PolicyDecision { Kind = PolicyDecisionKind.Deny, Reason = "not allowed" });
        return policy;
    }

    private sealed class RefusingExecutor : IOperationExecutor
    {
        public bool IsValid { get; init; }

        public string OperationId => OperationActorAuditTests.OperationId;

        public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new OperationValidation
            {
                IsValid = IsValid,
                Status = IsValid ? "valid" : "invalid",
                Messages = IsValid ? [] : [RefusalReason],
            });

        public Task<OperationHandle> SubmitAsync(
            OperationRequest request, OperationPolicyContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("A refused call must not actuate.");

        public Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        private readonly List<AuditEvent> _events = [];

        public string? UnavailableFor { get; init; }

        public IReadOnlyList<AuditEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            if (auditEvent.Action == UnavailableFor)
            {
                throw new IOException("The audit store is unavailable.");
            }

            lock (_events)
            {
                _events.Add(auditEvent);
            }

            return Task.FromResult<string?>($"audit-{Guid.NewGuid():N}");
        }
    }

    private sealed class StubDescriptorProvider : IOperationDescriptorProvider
    {
        public string ProviderId => "test";

        public Task<IReadOnlyList<IOperationDescriptor>> ListDescriptorsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<IOperationDescriptor>>(
            [
                new OperationDescriptor
                {
                    OperationId = OperationId,
                    ProviderId = "test",
                    Title = "Publish",
                    Description = "Publish a layer",
                    Category = "Publishing",
                    ExecutionKind = OperationExecutionKind.Synchronous,
                    ApprovalModel = OperationApprovalModel.None,
                    Policy = new OperationPolicyMetadata
                    {
                        BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
                        SideEffectClass = OperationSideEffectClass.CreatesMetadata,
                        Determinism = OperationDeterminism.Deterministic,
                        SupportsDryRun = false,
                    },
                },
            ]);
    }

    private sealed class CancelingDuringValidationExecutor(CancellationTokenSource requestCancellation)
        : IOperationExecutor
    {
        public string OperationId => OperationActorAuditTests.OperationId;

        public Task<OperationValidation> ValidateAsync(
            OperationRequest request,
            CancellationToken cancellationToken = default)
        {
            requestCancellation.Cancel();
            throw new OperationCanceledException(cancellationToken);
        }

        public Task<OperationHandle> SubmitAsync(
            OperationRequest request,
            OperationPolicyContext context,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Actuator must not run after canceled validation.");

        public Task<OperationStatus> GetStatusAsync(
            OperationHandle handle,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}

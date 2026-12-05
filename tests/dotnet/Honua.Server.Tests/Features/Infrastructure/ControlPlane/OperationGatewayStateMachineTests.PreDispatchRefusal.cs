// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using IOperationInstanceStore = Honua.Core.Features.Operations.Abstractions.IOperationInstanceStore;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class OperationGatewayStateMachineTests
{
    [UnitTheory]
    [InlineData(2)]
    [InlineData(3)]
    [Operation(Operations.TestInfrastructure)]
    public async Task ApplyApprovedProposal_PostAuditProposerRefusal_TerminatesBothRecordsWithoutActuating(int refusalAt)
    {
        var scenario = new PostAuditRefusalScenario(refusalAt: refusalAt);
        Assert.True(await scenario.Instances.TryCreateAsync(scenario.Accepted));

        var resolved = await scenario.Gateway.ApplyApprovedProposalAsync(scenario.Proposal.ProposalId,
            new OperationProposalApprovalContext { ApprovedBy = "human-approver", TenantId = string.Empty });

        var persisted = await scenario.Proposals.GetAsync(scenario.Proposal.ProposalId);
        Assert.Equal(OperationProposalStatus.Failed, resolved!.Status);
        Assert.Equal(OperationProposalStatus.Failed, persisted!.Status);
        Assert.False(scenario.Executor.Entered.Task.IsCompleted);
        Assert.Equal(refusalAt, scenario.AuthorityChecks);
        Assert.Contains(scenario.Audit.Events, entry => entry.Action == "operation.approved");
        var handle = await scenario.Instances.GetAsync(scenario.Accepted.OperationInstanceId);
        Assert.Equal(OperationHandleStatus.Failed, handle!.Status);
        Assert.Equal(persisted.ResolutionReason, handle.Reason);
        Assert.Equal(scenario.Proposal.ProposalId, handle.ProposalId);
    }

    [UnitTheory]
    [InlineData(2)]
    [InlineData(3)]
    [Operation(Operations.TestInfrastructure)]
    public async Task ApplyApprovedProposal_PostAuditCredentialCancellation_TerminatesBothRecordsWithoutActuating(int cancellationAt)
    {
        using var cancellation = new CancellationTokenSource();
        var scenario = new PostAuditRefusalScenario(refusalAt: cancellationAt, cancellation: cancellation);
        Assert.True(await scenario.Instances.TryCreateAsync(scenario.Accepted));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scenario.Gateway.ApplyApprovedProposalAsync(
            scenario.Proposal.ProposalId,
            new OperationProposalApprovalContext { ApprovedBy = "human-approver", TenantId = string.Empty },
            cancellation.Token));

        var persisted = await scenario.Proposals.GetAsync(scenario.Proposal.ProposalId);
        Assert.Equal(OperationProposalStatus.Cancelled, persisted!.Status);
        Assert.False(scenario.Executor.Entered.Task.IsCompleted);
        Assert.Equal(cancellationAt, scenario.AuthorityChecks);
        var handle = await scenario.Instances.GetAsync(scenario.Accepted.OperationInstanceId);
        Assert.Equal(OperationHandleStatus.Cancelled, handle!.Status);
        Assert.Equal(persisted.ResolutionReason, handle.Reason);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ApplyApprovedProposal_PostAuditCanonicalWriteFails_ProposalRemainsFailedWithoutActuating()
    {
        var instances = Substitute.For<IOperationInstanceStore>();
        var scenario = new PostAuditRefusalScenario(instances);
        instances.GetAsync(scenario.Accepted.OperationInstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<OperationHandle?>(scenario.Accepted));
        instances.SetAsync(Arg.Any<OperationHandle>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("Canonical store unavailable")));

        var error = await Record.ExceptionAsync(() =>
            scenario.Gateway.ApplyApprovedProposalAsync(scenario.Proposal.ProposalId,
                new OperationProposalApprovalContext { ApprovedBy = "human-approver", TenantId = string.Empty }));

        var persisted = await scenario.Proposals.GetAsync(scenario.Proposal.ProposalId);
        Assert.Equal(OperationProposalStatus.Failed, persisted!.Status);
        Assert.False(scenario.Executor.Entered.Task.IsCompleted);
        Assert.Equal(2, scenario.AuthorityChecks);
        Assert.IsType<IOException>(error);
        await instances.Received(1).SetAsync(Arg.Is<OperationHandle>(handle =>
            handle.Status == OperationHandleStatus.Failed && handle.Reason == persisted.ResolutionReason),
            Arg.Any<CancellationToken>());
    }

    private sealed class PostAuditRefusalScenario
    {
        private readonly Guid _keyId = Guid.NewGuid();
        public OperationProposal Proposal { get; }
        public InMemoryProposalStore Proposals { get; }
        public IOperationInstanceStore Instances { get; }
        public OperationHandle Accepted { get; }
        public PendingApprovalExecutor Executor { get; } = new();
        public RecordingAuditLog Audit { get; } = new();
        public OperationGateway Gateway { get; }
        public int AuthorityChecks { get; private set; }

        public PostAuditRefusalScenario(IOperationInstanceStore? instances = null, int refusalAt = 2,
            CancellationTokenSource? cancellation = null)
        {
            Proposal = CreateProposal("p-post-audit-refusal", OperationClass.Deploy, OperationProposalStatus.AwaitingApproval)
                with
            { RequestedBy = $"apikey:api-key:{_keyId:D}" };
            Proposals = new InMemoryProposalStore(Proposal);
            Instances = instances ?? new VolatileOperationInstanceStore();
            Accepted = CreateApprovalHandle(Proposal);
            Executor.Completion.SetResult("execution-id");
            var keys = Substitute.For<IAdminApiKeyStore>();
            keys.GetAsync(_keyId, Arg.Any<CancellationToken>()).Returns(_ =>
            {
                if (++AuthorityChecks < refusalAt) return Task.FromResult<AdminApiKeyRecord?>(CurrentKey());
                if (cancellation is null) return Task.FromResult<AdminApiKeyRecord?>(null);
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });
            Gateway = CanonicalOperationGatewayTestComposition.Build(Proposals, Substitute.For<IGuardrailLadder>(), [Executor],
                configure: services =>
                {
                    services.AddSingleton<IAuditLog>(Audit);
                    services.AddSingleton(Instances);
                    services.AddSingleton(new OperationProposerApiKeyAuthority(TimeProvider.System, keys));
                });
        }

        private AdminApiKeyRecord CurrentKey() => new(_keyId, "proposer", "test-prefix", [], ["admin:*"],
            Proposal.CreatedAt, Proposal.CreatedAt, null, null, null, null, "test");
    }

    [UnitTheory]
    [InlineData("metadata")]
    [InlineData("http")]
    [Operation(Operations.TestInfrastructure)]
    public async Task AgentProposal_SubmissionAudit_KeepsCanonicalAgentIdentity(string identitySource)
    {
        var ladder = Substitute.For<IGuardrailLadder>();
        ladder.Resolve(OperationClass.Deploy).Returns(
            new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "test"));
        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var context = identitySource == "http" ? new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, "canonical-agent"),
                new Claim(ClaimTypes.Role, "agent")], "test")),
            RequestServices = requestServices
        } : null;
        var audit = new RecordingAuditLog();
        var gateway = BuildGateway(new InMemoryProposalStore(), new DeployExecutor(), ladder,
            configure: services => services.AddSingleton<IAuditLog>(audit)
                .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = context }));

        var result = await gateway.RouteAsync(new OperationGatewayRequest
        {
            Kind = OperationClass.Deploy,
            RequestedBy = "canonical-agent",
            RequestedByAgent = identitySource == "metadata" ? "canonical-agent" : null
        });

        Assert.Equal(OperationGatewayOutcome.ProposalCreated, result.Outcome);
        var actor = identitySource == "http" ? "test:subject:-:canonical-agent" : "canonical-agent";
        Assert.Contains(audit.Events, item => item.Action == "operation.proposed"
            && item.Actor == actor && item.ActorType == AuditActorType.UserId
            && item.ActorAgent == actor);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.TestInfrastructure)]
    public async Task AgentApiKeyProposal_UnstampedIdentity_PreservesReplayAuthority(bool revoked)
    {
        var keyId = Guid.NewGuid();
        var actor = $"apikey:api-key:{keyId:D}";
        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("api_key_id", keyId.ToString("D")),
                new Claim(ClaimTypes.Role, "agent")], "apikey")),
            RequestServices = requestServices
        };
        var keys = Substitute.For<IAdminApiKeyStore>();
        var now = DateTimeOffset.UtcNow;
        var key = new AdminApiKeyRecord(keyId, "proposer", "test-prefix", [], ["admin:*"],
            now, now, null, null, null, null, "test");
        keys.GetAsync(keyId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<AdminApiKeyRecord?>(key));
        var ladder = Substitute.For<IGuardrailLadder>();
        ladder.Resolve(OperationClass.Deploy).Returns(
            new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "test"));
        var proposals = new InMemoryProposalStore();
        var audit = new RecordingAuditLog();
        var executor = new PendingApprovalExecutor();
        executor.Completion.SetResult("execution-id");
        var gateway = BuildGateway(proposals, executor, ladder, configure: services => services
            .AddSingleton<IAuditLog>(audit)
            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = context })
            .AddSingleton(new OperationProposerApiKeyAuthority(TimeProvider.System, keys)));

        var result = await gateway.RouteAsync(new OperationGatewayRequest
        {
            Kind = OperationClass.Deploy,
            RequestedBy = "untrusted-display-name"
        });
        Assert.Equal(OperationGatewayOutcome.ProposalCreated, result.Outcome);
        var proposal = await proposals.GetAsync(result.ProposalId!);
        Assert.Equal(actor, proposal!.RequestedBy);
        Assert.Equal(actor, proposal.RequestedByAgent);
        Assert.Contains(audit.Events, item => item.Action == "operation.proposed" && item.Actor == actor
            && item.ActorAgent == actor);
        Assert.All(audit.Events.Where(item => item.ResourceType == "operation_instance"),
            item => Assert.Equal(actor, item.Actor));

        keys.GetAsync(keyId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<AdminApiKeyRecord?>(
            revoked ? key with { RevokedAt = DateTimeOffset.UtcNow } : key));
        if (revoked)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                gateway.ApplyApprovedProposalAsync(proposal.ProposalId, ApprovedBy("human-approver")));
            Assert.False(executor.Entered.Task.IsCompleted);
            Assert.DoesNotContain(audit.Events, item => item.Action == "operation.submitted");
        }
        else
        {
            await gateway.ApplyApprovedProposalAsync(proposal.ProposalId, ApprovedBy("human-approver"));
            Assert.True(executor.Entered.Task.IsCompleted);
            Assert.Contains(audit.Events, item => item.Action == "operation.submitted"
                && item.Actor == actor && item.ActorAgent == actor);
        }
    }

    [UnitTheory]
    [InlineData("agent", true, "test:subject:-:canonical-agent")]
    [InlineData("admin", true, null)]
    [InlineData("agent", false, null)]
    [Operation(Operations.TestInfrastructure)]
    public async Task ApprovalDeniedAudit_BindsOnlyAuthenticatedAgentIdentity(
        string role, bool authenticated, string? expectedAgent)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, "canonical-agent"),
                new Claim(ClaimTypes.Role, role)], authenticated ? "test" : null))
        };
        var audit = new RecordingAuditLog();
        using var services = new ServiceCollection()
            .AddSingleton<IAuditLog>(audit)
            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = context })
            .BuildServiceProvider();
        var proposal = CreateProposal("agent-denied-approval", OperationClass.Deploy,
            OperationProposalStatus.AwaitingApproval);

        await OperationApprovalDenialRecorder.RecordAsync(
            services.GetRequiredService<IServiceScopeFactory>(),
            new OperationApprovalDenial
            {
                Subject = OperationApprovalDenialSubject.For(proposal),
                Actor = "canonical-agent",
                Reason = OperationApprovalDenialReason.HumanSessionRequired,
                Decision = OperationApprovalDecision.Approve,
            },
            CancellationToken.None);

        var record = Assert.Single(audit.Events);
        Assert.Equal("operation.approval_denied", record.Action);
        Assert.Equal(AuditOutcome.Denied, record.Outcome);
        Assert.Equal(expectedAgent, record.ActorAgent);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ApplyApprovedAgentProposal_ExecutionKeepsCanonicalAgentIdentity()
    {
        var proposal = CanonicalOperationGatewayTestComposition.WithVersionedInitiation(
            CreateProposal("agent-audit-replay", OperationClass.Deploy, OperationProposalStatus.AwaitingApproval) with
            {
                RequestedBy = "canonical-agent",
                RequestedByAgent = "canonical-agent"
            });
        var audit = new RecordingAuditLog();
        var executor = new PendingApprovalExecutor();
        executor.Completion.SetResult("execution-id");
        var gateway = BuildGateway(new InMemoryProposalStore(proposal), executor,
            configure: services => services.AddSingleton<IAuditLog>(audit));

        await gateway.ApplyApprovedProposalAsync(proposal.ProposalId, ApprovedBy("human-approver"));

        Assert.True(executor.Entered.Task.IsCompleted);
        Assert.Contains(audit.Events, item => item.Action == "operation.submitted"
            && item.Actor == "canonical-agent" && item.ActorType == AuditActorType.UserId
            && item.ActorAgent == "canonical-agent");
        Assert.Contains(audit.Events, item => item.Action == "operation.approved"
            && item.Actor == "human-approver" && item.ActorType == AuditActorType.UserId
            && item.ActorAgent == null);
    }
}

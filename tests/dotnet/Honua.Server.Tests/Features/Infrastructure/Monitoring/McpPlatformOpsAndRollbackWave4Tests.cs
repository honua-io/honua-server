// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class McpPlatformOpsAndRollbackWave4Tests
{
    // --- AP-1: McpPlatformOpsReader.EnsureOpsReadAsync enforces PlatformDeployAuthority ---

    [UnitTest]
    public async Task McpPlatformOpsReader_ReadMethods_DenyTenantScopedAdminWhenMultiTenancyEnabled()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        var composeObserver = Substitute.For<IManagedComposeObserver>();
        using var services = McpPlatformOpsReaderTests.CreateServices(
            tenantOptions: new TenantContextOptions { Enabled = true },
            managedComposeObserver: composeObserver);
        var reader = McpPlatformOpsReaderTests.CreateReader(store: workflowStore, services: services);
        var tenantAdmin = CreatePrincipal(roles: ["admin"], tenantId: "tenant-a");

        var releaseAct = () => reader.GetPlatformReleaseStatusAsync(tenantAdmin, CancellationToken.None);
        var opsAct = () => reader.GetDeployOperationsAsync(tenantAdmin, new McpDeployOperationsArgument(), CancellationToken.None);
        var kindsAct = () => reader.GetSupportedOperationKindsAsync(tenantAdmin, CancellationToken.None);

        foreach (var act in new Func<Task>[] { releaseAct, opsAct, kindsAct })
        {
            var denial = (await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()).Which;
            denial.PolicyCode.Should().Be(PlatformDeployAuthority.DenialCode);
            denial.ResourceType.Should().Be(OperatorResourceType.Deployment);
            denial.Operation.Should().Be(OperatorOperation.Read);
        }

        workflowStore.ReceivedCalls().Should().BeEmpty();
        composeObserver.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task McpPlatformOpsReader_ReadMethods_AllowPlatformAdminAndSingleTenantAdmin()
    {
        using var multiTenantServices = McpPlatformOpsReaderTests.CreateServices(
            tenantOptions: new TenantContextOptions { Enabled = true });
        var multiTenantReader = McpPlatformOpsReaderTests.CreateReader(services: multiTenantServices);
        var platformAdmin = CreatePrincipal(roles: ["admin", "platform_admin"], tenantId: "tenant-a");

        var release = await multiTenantReader.GetPlatformReleaseStatusAsync(platformAdmin, CancellationToken.None);
        release.ValueKind.Should().Be(JsonValueKind.Object);

        using var singleTenantServices = McpPlatformOpsReaderTests.CreateServices(
            tenantOptions: new TenantContextOptions { Enabled = false });
        var singleTenantReader = McpPlatformOpsReaderTests.CreateReader(services: singleTenantServices);
        var tenantScopedInSingleTenant = CreatePrincipal(roles: ["admin"], tenantId: "tenant-a");

        var kinds = await singleTenantReader.GetSupportedOperationKindsAsync(tenantScopedInSingleTenant, CancellationToken.None);
        kinds.SupportedKinds.Should().NotBeNull();
    }

    // --- AP-2: PublishedOperationTool + WorkflowRollbackOperationExecutor + OperationGateway ---

    [UnitTheory]
    [InlineData(WorkflowRollbackOperations.Deploy)]
    [InlineData(WorkflowRollbackOperations.CoordinatedRelease)]
    public async Task PublishedOperationTool_ControlPlaneRollback_RejectsNonAdminBeforeInvoker(string operationId)
    {
        var descriptor = WorkflowRollbackOperations.BuildDescriptors()
            .OfType<OperationDescriptor>()
            .Single(candidate => candidate.OperationId == operationId);
        var invoker = Substitute.For<IOperationInvoker, IOperationProposalSubmitter>();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Failed());

        var tool = new PublishedOperationTool(descriptor, "cat-w4", NullLogger.Instance)
        {
            HasApprovalMapper = true,
        };
        var http = BuildMcpHttpContext(
            CreatePrincipal(roles: ["viewer"], tenantId: null),
            invoker,
            authorization,
            new TenantContextOptions { Enabled = false });

        var act = () => tool.InvokeAsync(http, BuildRollbackArgs(operationId), CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        invoker.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(WorkflowRollbackOperations.Deploy)]
    [InlineData(WorkflowRollbackOperations.CoordinatedRelease)]
    public async Task PublishedOperationTool_ControlPlaneRollback_RejectsTenantBoundAdminBeforeProposal(string operationId)
    {
        var descriptor = WorkflowRollbackOperations.BuildDescriptors()
            .OfType<OperationDescriptor>()
            .Single(candidate => candidate.OperationId == operationId);
        var invoker = Substitute.For<IOperationInvoker, IOperationProposalSubmitter>();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Success());

        var tool = new PublishedOperationTool(descriptor, "cat-w4", NullLogger.Instance)
        {
            HasApprovalMapper = true,
        };
        var http = BuildMcpHttpContext(
            CreatePrincipal(roles: ["admin"], tenantId: "tenant-a"),
            invoker,
            authorization,
            new TenantContextOptions { Enabled = true });

        var act = () => tool.InvokeAsync(http, BuildRollbackArgs(operationId), CancellationToken.None);

        var denial = (await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()).Which;
        denial.PolicyCode.Should().Be(PlatformDeployAuthority.DenialCode);
        invoker.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(WorkflowRollbackOperations.Deploy)]
    [InlineData(WorkflowRollbackOperations.CoordinatedRelease)]
    public async Task WorkflowRollbackExecutor_PrepareAsync_RejectsTenantBoundAdminAndUnpinnedReplay(string operationId)
    {
        var tenantAdmin = CreatePrincipal(roles: ["admin"], tenantId: "tenant-a");
        var platformAdmin = CreatePrincipal(roles: ["admin", "platform_admin"], tenantId: "tenant-a");
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = tenantAdmin } };
        using var services = new ServiceCollection()
            .AddSingleton<IHttpContextAccessor>(accessor)
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = true }))
            .BuildServiceProvider();

        WorkflowRollbackOperationExecutor executor = operationId == WorkflowRollbackOperations.Deploy
            ? new DeployRollbackOperationExecutor(services, TimeProvider.System)
            : new CoordinatedReleaseRollbackOperationExecutor(services, TimeProvider.System);

        var request = BuildRollbackRequest(operationId);
        var initialContext = new OperationPolicyContext
        {
            OperationInstanceId = "opinst-1",
            CorrelationId = "corr-1",
            PrincipalId = "bearer:subject:https%3A%2F%2Fidp.example:alice",
        };

        // Pre-proposal: tenant-bound admin is rejected before any proposal is created.
        var tenantAct = () => executor.PrepareAsync(request, initialContext, CancellationToken.None);
        await tenantAct.Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage($"*{PlatformDeployAuthority.DenialMessage}*");

        // Pre-proposal: forged caller-supplied pin is rejected even for a platform admin.
        accessor.HttpContext = new DefaultHttpContext { User = platformAdmin };
        var forgedRequest = request with
        {
            Parameters = new Dictionary<string, string?>(request.Parameters, StringComparer.Ordinal)
            {
                [WorkflowRollbackOperations.PlatformAuthorityActorPin] = initialContext.PrincipalId,
            },
        };
        var forgedAct = () => executor.PrepareAsync(forgedRequest, initialContext, CancellationToken.None);
        await forgedAct.Should().ThrowAsync<ArgumentException>();

        // Pre-proposal: legitimate platform admin succeeds and receives the server-stamped proposer pin.
        var prepared = await executor.PrepareAsync(request, initialContext, CancellationToken.None);
        prepared.Parameters[WorkflowRollbackOperations.PlatformAuthorityActorPin].Should().Be(initialContext.PrincipalId);

        // Replay: even when the approving HttpContext.User is a platform admin, an unpinned proposal is rejected.
        var replayContext = initialContext with { ApprovedProposalId = "proposal-1" };
        var unpinnedReplayAct = () => executor.PrepareAsync(request, replayContext, CancellationToken.None);
        await unpinnedReplayAct.Should().ThrowAsync<UnauthorizedAccessException>();

        // Replay: a properly prepared request with matching proposer pin passes.
        var replayed = await executor.PrepareAsync(prepared, replayContext, CancellationToken.None);
        replayed.OperationId.Should().Be(operationId);
    }

    [UnitTest]
    public async Task OperationGateway_ApplyApprovedRollbackProposal_RejectsMissingPinOrDemotedProposer()
    {
        const string proposerActor = "bearer:subject:https%3A%2F%2Fidp.example:alice";
        var unpinnedRequest = BuildRollbackRequest(WorkflowRollbackOperations.Deploy);
        var unpinnedPayload = JsonSerializer.Serialize(
            AdminApiOperationApprovalPayload.From(
                unpinnedRequest,
                new OperationPolicyContext { PrincipalId = proposerActor, TenantId = "tenant-a" }),
            AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload);
        var unpinnedPlan = new OperationProposalPlan
        {
            Summary = "Rollback deploy",
            RiskLevel = ProposalRiskLevel.High,
            ExecutionPayload = unpinnedPayload,
        };
        var unpinnedProposal = new OperationProposal
        {
            ProposalId = "prop-unpinned",
            TenantId = "tenant-a",
            OperationId = WorkflowRollbackOperations.Deploy,
            Kind = OperationClass.Deploy,
            Status = OperationProposalStatus.AwaitingApproval,
            RequestedBy = proposerActor,
            Plan = unpinnedPlan,
            SealedPlanHash = OperationApprovalPlanSeal.Compute(unpinnedPlan),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = 1,
        };

        var canonicalInvoker = Substitute.For<IOperationInvoker>();
        var membershipSource = Substitute.For<IPrincipalMembershipSource>();
        membershipSource.ResolveMembershipAsync("alice", "https://idp.example", Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(IsActive: true, Roles: ["admin"]));

        var auditLog = new PersistedAuditLog();
        using var services = new ServiceCollection()
            .AddSingleton<IAuditLog>(auditLog)
            .AddSingleton(canonicalInvoker)
            .AddSingleton<IOperationApprovalRequestMapper>(
                new WorkflowRollbackApprovalRequestMapper(WorkflowRollbackOperations.Deploy))
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = true }))
            .AddSingleton(membershipSource)
            .BuildServiceProvider();

        var humanApprovalVerifier = Substitute.For<IOperationHumanApprovalVerifier>();
        humanApprovalVerifier.VerifyAsync(
                Arg.Any<OperationProposal>(),
                Arg.Any<OperationProposalApprovalContext>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var p = call.Arg<OperationProposal>();
                var a = call.Arg<OperationProposalApprovalContext>();
                return Task.FromResult(new OperationHumanApprovalEvidence
                {
                    Version = OperationHumanApprovalEvidence.CurrentVersion,
                    ActorId = a.ApprovedBy,
                    Channel = OperationHumanApprovalEvidence.InteractiveOidcChannel,
                    SessionReference = "sess-1",
                    CapabilityReference = "cap-1",
                    PlanHash = p.SealedPlanHash ?? string.Empty,
                    InitiationDigest = "init-1",
                    BindingDigest = "bind-1",
                    ProposalVersion = p.Version,
                    ApprovedAt = DateTimeOffset.UtcNow,
                });
            });

        var unpinnedStore = new SingleProposalStore(unpinnedProposal);
        var gateway = new OperationGateway(
            Substitute.For<IGuardrailLadder>(),
            unpinnedStore,
            services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IProposalNotifier>(),
            NullLogger<OperationGateway>.Instance,
            humanApprovalVerifier: humanApprovalVerifier);

        var approval = new OperationProposalApprovalContext
        {
            ApprovedBy = "bearer:subject:https%3A%2F%2Fidp.example:platform-approver",
            TenantId = "tenant-a",
        };

        // Case 1: unpinned proposal rejected before claim/dispatch.
        var unpinnedAct = () => gateway.ApplyApprovedProposalAsync("prop-unpinned", approval, CancellationToken.None);
        await unpinnedAct.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{PlatformDeployAuthority.DenialMessage}*");
        canonicalInvoker.ReceivedCalls().Should().BeEmpty();

        // Case 2: pinned proposal whose proposer was demoted (tenant-scoped admin without platform_admin) is also rejected.
        var pinnedRequest = unpinnedRequest with
        {
            Parameters = new Dictionary<string, string?>(unpinnedRequest.Parameters, StringComparer.Ordinal)
            {
                [WorkflowRollbackOperations.PlatformAuthorityActorPin] = proposerActor,
            },
        };
        var pinnedPayload = JsonSerializer.Serialize(
            AdminApiOperationApprovalPayload.From(
                pinnedRequest,
                new OperationPolicyContext { PrincipalId = proposerActor, TenantId = "tenant-a" }),
            AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload);
        var pinnedPlan = new OperationProposalPlan
        {
            Summary = "Rollback deploy",
            RiskLevel = ProposalRiskLevel.High,
            ExecutionPayload = pinnedPayload,
        };
        var demotedProposal = unpinnedProposal with
        {
            ProposalId = "prop-demoted",
            Plan = pinnedPlan,
            SealedPlanHash = OperationApprovalPlanSeal.Compute(pinnedPlan),
        };
        var demotedGateway = new OperationGateway(
            Substitute.For<IGuardrailLadder>(),
            new SingleProposalStore(demotedProposal),
            services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IProposalNotifier>(),
            NullLogger<OperationGateway>.Instance,
            humanApprovalVerifier: humanApprovalVerifier);

        var demotedAct = () => demotedGateway.ApplyApprovedProposalAsync("prop-demoted", approval, CancellationToken.None);
        await demotedAct.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{PlatformDeployAuthority.DenialMessage}*");
        canonicalInvoker.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("administrator", false)]
    [InlineData("release-ops-admin", true)]
    public async Task OperationGateway_ApplyApprovedRollbackProposal_AllowsConfiguredManagedAdminRolesForUnboundProposer(
        string managedRole,
        bool configureCustomOidcRole)
    {
        const string proposerActor = "bearer:subject:https%3A%2F%2Fidp.example:alice";
        var pinnedRequest = BuildRollbackRequest(WorkflowRollbackOperations.Deploy) with
        {
            Parameters = new Dictionary<string, string?>(
                BuildRollbackRequest(WorkflowRollbackOperations.Deploy).Parameters,
                StringComparer.Ordinal)
            {
                [WorkflowRollbackOperations.PlatformAuthorityActorPin] = proposerActor,
            },
        };
        var pinnedPayload = JsonSerializer.Serialize(
            AdminApiOperationApprovalPayload.From(
                pinnedRequest,
                new OperationPolicyContext { PrincipalId = proposerActor, TenantId = null }),
            AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload);
        var pinnedPlan = new OperationProposalPlan
        {
            Summary = "Rollback deploy",
            RiskLevel = ProposalRiskLevel.High,
            ExecutionPayload = pinnedPayload,
        };
        var unboundProposal = new OperationProposal
        {
            ProposalId = "prop-managed-admin",
            TenantId = null,
            OperationId = WorkflowRollbackOperations.Deploy,
            Kind = OperationClass.Deploy,
            Status = OperationProposalStatus.AwaitingApproval,
            RequestedBy = proposerActor,
            Plan = pinnedPlan,
            SealedPlanHash = OperationApprovalPlanSeal.Compute(pinnedPlan),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = 1,
        };

        var canonicalInvoker = Substitute.For<IOperationInvoker>();
        canonicalInvoker.SubmitAsync(
                Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new OperationHandle
            {
                OperationId = WorkflowRollbackOperations.Deploy,
                OperationInstanceId = "opinst-replay",
                CorrelationId = "corr-replay",
                Status = OperationHandleStatus.Completed,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        var membershipSource = Substitute.For<IPrincipalMembershipSource>();
        membershipSource.ResolveMembershipAsync("alice", "https://idp.example", Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(IsActive: true, Roles: [managedRole]));

        var serviceCollection = new ServiceCollection()
            .AddSingleton<IAuditLog>(new PersistedAuditLog())
            .AddSingleton(canonicalInvoker)
            .AddSingleton<IOperationApprovalRequestMapper>(
                new WorkflowRollbackApprovalRequestMapper(WorkflowRollbackOperations.Deploy))
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = true }))
            .AddSingleton(membershipSource);
        if (configureCustomOidcRole)
        {
            serviceCollection.AddSingleton(Options.Create(new OidcAuthenticationOptions
            {
                AdminRoles = [managedRole],
            }));
        }

        using var services = serviceCollection.BuildServiceProvider();
        var humanApprovalVerifier = CreatePassingHumanApprovalVerifier();
        var gateway = new OperationGateway(
            Substitute.For<IGuardrailLadder>(),
            new SingleProposalStore(unboundProposal),
            services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IProposalNotifier>(),
            NullLogger<OperationGateway>.Instance,
            humanApprovalVerifier: humanApprovalVerifier);

        var approval = new OperationProposalApprovalContext
        {
            ApprovedBy = "bearer:subject:https%3A%2F%2Fidp.example:platform-approver",
            TenantId = string.Empty,
        };

        var resolved = await gateway.ApplyApprovedProposalAsync("prop-managed-admin", approval, CancellationToken.None);

        resolved.Should().NotBeNull();
        resolved!.Status.Should().Be(OperationProposalStatus.Succeeded);
        await canonicalInvoker.Received(1).SubmitAsync(
            Arg.Any<OperationRequest>(),
            Arg.Any<OperationPolicyContext>(),
            Arg.Any<CancellationToken>());

        // Multi-tenant tenant-bound proposals must still require a MultiTenantAdminRoles grant.
        var tenantBoundProposal = unboundProposal with
        {
            ProposalId = "prop-tenant-bound-managed-admin",
            TenantId = "tenant-a",
        };
        var tenantGateway = new OperationGateway(
            Substitute.For<IGuardrailLadder>(),
            new SingleProposalStore(tenantBoundProposal),
            services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IProposalNotifier>(),
            NullLogger<OperationGateway>.Instance,
            humanApprovalVerifier: humanApprovalVerifier);

        var tenantAct = () => tenantGateway.ApplyApprovedProposalAsync(
            "prop-tenant-bound-managed-admin",
            approval with { TenantId = "tenant-a" },
            CancellationToken.None);
        await tenantAct.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{PlatformDeployAuthority.DenialMessage}*");
    }

    private static IOperationHumanApprovalVerifier CreatePassingHumanApprovalVerifier()
    {
        var verifier = Substitute.For<IOperationHumanApprovalVerifier>();
        verifier.VerifyAsync(
                Arg.Any<OperationProposal>(),
                Arg.Any<OperationProposalApprovalContext>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var p = call.Arg<OperationProposal>();
                var a = call.Arg<OperationProposalApprovalContext>();
                return Task.FromResult(new OperationHumanApprovalEvidence
                {
                    Version = OperationHumanApprovalEvidence.CurrentVersion,
                    ActorId = a.ApprovedBy,
                    Channel = OperationHumanApprovalEvidence.InteractiveOidcChannel,
                    SessionReference = "sess-1",
                    CapabilityReference = "cap-1",
                    PlanHash = p.SealedPlanHash ?? string.Empty,
                    InitiationDigest = "init-1",
                    BindingDigest = "bind-1",
                    ProposalVersion = p.Version,
                    ApprovedAt = DateTimeOffset.UtcNow,
                });
            });
        return verifier;
    }

    private static ClaimsPrincipal CreatePrincipal(string[] roles, string? tenantId)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "ops-user"),
            new(ClaimTypes.NameIdentifier, "ops-user"),
        };
        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            claims.Add(new Claim("tid", tenantId));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static DefaultHttpContext BuildMcpHttpContext(
        ClaimsPrincipal principal,
        IOperationInvoker invoker,
        IAuthorizationService authorization,
        TenantContextOptions tenantOptions)
    {
        var services = new ServiceCollection()
            .AddSingleton(invoker)
            .AddSingleton(authorization)
            .AddSingleton(Options.Create(tenantOptions))
            .BuildServiceProvider();
        return new DefaultHttpContext
        {
            User = principal,
            RequestServices = services,
        };
    }

    private static JsonElement BuildRollbackArgs(string operationId)
    {
        var json = operationId == WorkflowRollbackOperations.Deploy
            ? """{"targetOperationId":"wf-1","approvedDataAffecting":false,"approvedRequiresApproval":true}"""
            : """{"targetOperationId":"wf-1"}""";
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static OperationRequest BuildRollbackRequest(string operationId) => new()
    {
        OperationId = operationId,
        Parameters = operationId == WorkflowRollbackOperations.Deploy
            ? new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [WorkflowRollbackOperations.TargetOperationId] = "wf-1",
                [WorkflowRollbackOperations.ApprovedDataAffecting] = "false",
                [WorkflowRollbackOperations.ApprovedRequiresApproval] = "true",
            }
            : new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [WorkflowRollbackOperations.TargetOperationId] = "wf-1",
            },
    };

    private sealed class PersistedAuditLog : IAuditLog
    {
        private int _count;

        public bool IsPersisted => true;

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>($"audit-{Interlocked.Increment(ref _count)}");
    }

    private sealed class SingleProposalStore(OperationProposal proposal) : IOperationProposalStore
    {
        private OperationProposal _proposal = proposal;

        public Task<OperationProposal?> GetAsync(string proposalId, CancellationToken cancellationToken = default)
            => Task.FromResult<OperationProposal?>(_proposal.ProposalId == proposalId ? _proposal : null);

        public Task<bool> TrySetAsync(OperationProposal proposal, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            if (_proposal.ProposalId != proposal.ProposalId || _proposal.Version != proposal.Version)
            {
                return Task.FromResult(false);
            }

            _proposal = proposal with { Version = proposal.Version + 1 };
            return Task.FromResult(true);
        }

        public Task<bool> TryCreateAsync(OperationProposal proposal, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<OperationProposal>> ListActiveAsync(
            OperationClass? kind = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OperationProposal>>([_proposal]);

        public Task<bool> TryAcquireLeaseAsync(
            string operationId,
            string ownerId,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RenewLeaseAsync(
            string operationId,
            string ownerId,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class AdminOperationApprovalBridgeTests
{
    [UnitTest]
    public void ServicePublishMapper_MapsTypedReplayContractWithoutLegacyAlias()
    {
        var mapper = new ServicePublishApprovalRequestMapper();

        var mapped = mapper.Map(new OperationApprovalRequestContext
        {
            Descriptor = ServicePublishOperation.BuildDescriptor(),
            Request = new OperationRequest
            {
                OperationId = ServicePublishOperation.OperationId,
                ConnectionId = "connection-1",
                ServiceName = "roads",
                DryRun = true,
                Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["schema"] = "public",
                    ["table"] = "roads",
                    ["layerName"] = "Roads",
                },
            },
            Context = Context() with { TenantId = "tenant-a", SchemaName = "tenant_a" },
            Decision = Decision(),
        });

        mapped.Kind.Should().Be(OperationClass.ServicePublish);
        mapped.Kind.Should().NotBe(OperationClass.AdminConfigChange);
        mapped.Kind.Should().NotBe(OperationClass.Deploy);
        mapped.Kind.Should().NotBe(OperationClass.MetadataRelease);
        mapped.Kind.Should().NotBe(OperationClass.Geoprocess);
        mapped.OperationInstanceId.Should().Be("opinst-123");
        mapped.CorrelationId.Should().Be("corr-123");
        mapped.Plan.Should().NotBeNull();
        mapped.Plan!.ExecutionPayload.Should().Be(mapped.ExecutionPayload);
        mapped.Plan.Summary.Should().Be("Publish table \"public.roads\" as layer \"Roads\" in service \"roads\".");
        mapped.ExecutionPayload.Should().Contain("\"layerName\":\"Roads\"");
        mapped.ExecutionPayload.Should().Contain("\"dryRun\":true");
        mapped.ExecutionPayload.Should().Contain("\"tenantId\":\"tenant-a\"");
        mapped.ExecutionPayload.Should().Contain("\"schemaName\":\"tenant_a\"");

        var replay = mapper.MapReplay(mapped);
        replay.Request.OperationId.Should().Be(ServicePublishOperation.OperationId);
        replay.Request.ConnectionId.Should().Be("connection-1");
        replay.Request.Parameters["schema"].Should().Be("public");
        replay.Request.Parameters["table"].Should().Be("roads");
        replay.Request.Parameters["layerName"].Should().Be("Roads");
        replay.TenantId.Should().Be("tenant-a");
        replay.SchemaName.Should().Be("tenant_a");
    }

    [UnitTest]
    public async Task CreateProposalAsync_DurableStoreWithoutGateway_ReturnsNonDurableFailure()
    {
        // A real proposal store with no gateway is a composition defect, not a host without a job store:
        // the bridge keeps its fail-closed non-durable result rather than naming a missing job store.
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IOperationProposalStore>());
        var bridge = CreateBridge(services.BuildServiceProvider());

        var result = await bridge.CreateProposalAsync(
            Descriptor(),
            Request(),
            Context(),
            Decision());

        result.IsDurable.Should().BeFalse();
        result.ProposalId.Should().BeNull();
        result.AuditId.Should().BeNull();
        result.Reason.Should().Contain("gateway is unavailable");
    }

    [UnitTest]
    public async Task CreateProposalAsync_NoDurableControlPlane_RefusesWithTypedSystemDatabaseDependency()
    {
        // No gateway and no durable proposal store (absent, or the Redis-off placeholder): the
        // control plane was never composed, so the bridge refuses with the typed receipt.
        foreach (var services in new[]
                 {
                     new ServiceCollection(),
                     new ServiceCollection().AddSingleton<IOperationProposalStore, UnavailableOperationProposalStore>(),
                 })
        {
            var bridge = CreateBridge(services.BuildServiceProvider());

            var refusal = await Assert.ThrowsAsync<CapabilityUnavailableException>(
                () => bridge.CreateProposalAsync(Descriptor(), Request(), Context(), Decision()));

            refusal.MissingDependency.Should().Be(CapabilityUnavailableCodes.SystemDatabaseDependency);
            refusal.Capability.Should().Be(CapabilityUnavailableCodes.ControlPlaneProposalsCapability);
        }
    }

    [UnitTest]
    public async Task CreateProposalAsync_GatewayOmitsAuditIdentity_ReturnsNonDurableFailure()
    {
        var gateway = Substitute.For<IOperationGateway>();
        gateway.CreateApprovalProposalAsync(
                Arg.Any<string>(),
                Arg.Any<OperationGatewayRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.ProposalCreated,
                Decision = GatewayDecision(),
                ProposalId = "proposal-123",
                AuditId = null,
                Message = "Proposal store accepted the request but audit did not.",
            });
        var services = new ServiceCollection()
            .AddSingleton(gateway)
            .AddSingleton(AllowApprovalGuardrail())
            .BuildServiceProvider();
        var bridge = CreateBridge(services);

        var result = await bridge.CreateProposalAsync(
            Descriptor(),
            Request(),
            Context() with
            {
                ScopeGoverned = true,
                Roles = ["agent"],
                RecognizedScopes = ["honua.mcp.update"],
            },
            Decision());

        result.IsDurable.Should().BeFalse();
        result.ProposalId.Should().BeNull("a proposal without a joined audit receipt is not actionable");
        result.AuditId.Should().BeNull();
    }

    [UnitTest]
    public async Task CreateProposalAsync_DurableGateway_ReturnsSeparateJoinedIdentities()
    {
        OperationGatewayRequest? captured = null;
        var gateway = Substitute.For<IOperationGateway>();
        gateway.CreateApprovalProposalAsync(
                Arg.Is<string>(value => value == "opinst-123"),
                Arg.Do<OperationGatewayRequest>(request => captured = request),
                Arg.Any<CancellationToken>())
            .Returns(new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.ProposalCreated,
                Decision = GatewayDecision(),
                ProposalId = "proposal-123",
                AuditId = "audit-456",
            });
        var services = new ServiceCollection()
            .AddSingleton(gateway)
            .AddSingleton(AllowApprovalGuardrail())
            .BuildServiceProvider();
        var bridge = CreateBridge(services);

        var result = await bridge.CreateProposalAsync(
            Descriptor(),
            Request(),
            Context() with
            {
                ScopeGoverned = true,
                Roles = ["agent"],
                RecognizedScopes = ["honua.mcp.update"],
            },
            Decision());

        result.IsDurable.Should().BeTrue();
        result.ProposalId.Should().Be("proposal-123");
        result.AuditId.Should().Be("audit-456");
        captured.Should().NotBeNull();
        captured!.OperationId.Should().Be("admin.test");
        captured.OperationInstanceId.Should().Be("opinst-123");
        captured.CorrelationId.Should().Be("corr-123");
        captured.ScopeGoverned.Should().BeTrue();
        captured.RecognizedScopes.Should().Equal("honua.mcp.update");
        captured.RequestedBy.Should().Be(Context().PrincipalId);
        captured.RequestedByAgent.Should().Be(Context().PrincipalId);
        captured.OperationInstanceId.Should().NotBe(result.ProposalId);
    }

    [UnitTest]
    public async Task CreateProposalAsync_ForwardsInvocationIdempotencyKey_ToDurableProposal()
    {
        var captured = await CaptureGatewayRequestAsync(
            CreateBridge,
            Request(),
            Context() with { IdempotencyKey = "scoped-invocation-key" });

        captured.IdempotencyKey.Should().Be("scoped-invocation-key",
            "a retry must fold onto the sealed proposal instead of minting a duplicate (#3361)");
    }

    [UnitTest]
    public async Task CreateProposalAsync_MapperScopedIdempotencyKey_WinsOverInvocationKey()
    {
        var captured = await CaptureGatewayRequestAsync(
            services => new AdminOperationApprovalBridge(
                services,
                [new TestMapper("mapper-scoped-key")],
                NullLogger<AdminOperationApprovalBridge>.Instance),
            Request(),
            Context() with { IdempotencyKey = "scoped-invocation-key" });

        captured.IdempotencyKey.Should().Be("mapper-scoped-key");
    }

    private static async Task<OperationGatewayRequest> CaptureGatewayRequestAsync(
        Func<IServiceProvider, AdminOperationApprovalBridge> createBridge,
        OperationRequest request,
        OperationPolicyContext context)
    {
        OperationGatewayRequest? captured = null;
        var gateway = Substitute.For<IOperationGateway>();
        gateway.CreateApprovalProposalAsync(
                Arg.Any<string>(),
                Arg.Do<OperationGatewayRequest>(value => captured = value),
                Arg.Any<CancellationToken>())
            .Returns(new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.ProposalCreated,
                Decision = GatewayDecision(),
                ProposalId = "proposal-123",
                AuditId = "audit-456",
            });
        var services = new ServiceCollection()
            .AddSingleton(gateway)
            .AddSingleton(AllowApprovalGuardrail())
            .BuildServiceProvider();

        var result = await createBridge(services).CreateProposalAsync(Descriptor(), request, context, Decision());

        result.IsDurable.Should().BeTrue();
        captured.Should().NotBeNull();
        return captured!;
    }

    [UnitTest]
    public async Task CreateProposalAsync_ScopeGovernedWithoutRecognizedScopes_FailsBeforePersistence()
    {
        var gateway = Substitute.For<IOperationGateway>();
        var services = new ServiceCollection()
            .AddSingleton(gateway)
            .AddSingleton(AllowApprovalGuardrail())
            .BuildServiceProvider();

        var result = await CreateBridge(services).CreateProposalAsync(
            Descriptor(),
            Request(),
            Context() with { ScopeGoverned = true },
            Decision());

        result.IsDurable.Should().BeFalse();
        result.Reason.Should().Contain("no recognized scope authority");
        await gateway.DidNotReceiveWithAnyArgs()
            .CreateApprovalProposalAsync(default!, default!, default);
    }

    [UnitTest]
    public async Task CreateProposalAsync_BlockedControlPlaneClass_FailsBeforePersistence()
    {
        var gateway = Substitute.For<IOperationGateway>();
        var guardrail = Substitute.For<IGuardrailLadder>();
        guardrail.Resolve(OperationClass.AdminConfigChange)
            .Returns(new GuardrailDecision(
                GuardrailTier.Blocked,
                OperationClass.AdminConfigChange,
                HonuaEdition.Pro,
                "operator-blocked"));
        var services = new ServiceCollection()
            .AddSingleton(gateway)
            .AddSingleton(guardrail)
            .BuildServiceProvider();

        var result = await CreateBridge(services).CreateProposalAsync(
            Descriptor(), Request(), Context(), Decision());

        result.IsDurable.Should().BeFalse();
        result.Reason.Should().Contain("guardrail blocks");
        await gateway.DidNotReceiveWithAnyArgs()
            .CreateApprovalProposalAsync(default!, default!, default);
    }

    private static AdminOperationApprovalBridge CreateBridge(IServiceProvider services)
        => new(
            services,
            [new TestMapper()],
            NullLogger<AdminOperationApprovalBridge>.Instance);

    private static OperationRequest Request() => new() { OperationId = "admin.test" };

    private static OperationPolicyContext Context() => new()
    {
        OperationInstanceId = "opinst-123",
        CorrelationId = "corr-123",
        PrincipalId = "operator-1",
    };

    private static PolicyDecision Decision() => new()
    {
        Kind = PolicyDecisionKind.RequireApproval,
        ApprovalLane = "operator-gate",
    };

    private static OperationDescriptor Descriptor() => new()
    {
        OperationId = "admin.test",
        ProviderId = "test",
        Title = "Test operation",
        Description = "Test approval bridge.",
        Category = "admin",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
            SideEffectClass = OperationSideEffectClass.MutatesData,
            Determinism = OperationDeterminism.Deterministic,
            SupportsDryRun = true,
        },
    };

    private static GuardrailDecision GatewayDecision()
        => new(GuardrailTier.RequiresApproval, OperationClass.AdminConfigChange, HonuaEdition.Pro, "test");

    private static IGuardrailLadder AllowApprovalGuardrail()
    {
        var guardrail = Substitute.For<IGuardrailLadder>();
        guardrail.Resolve(Arg.Any<OperationClass>()).Returns(call =>
            new GuardrailDecision(
                GuardrailTier.RequiresApproval,
                call.Arg<OperationClass>(),
                HonuaEdition.Pro,
                "test"));
        return guardrail;
    }

    private sealed class TestMapper(string? idempotencyKey = null) : IOperationApprovalRequestMapper
    {
        public string OperationId => "admin.test";

        public OperationGatewayRequest Map(OperationApprovalRequestContext input)
            => new()
            {
                Kind = OperationClass.AdminConfigChange,
                RequestedBy = input.Context.PrincipalId,
                ExecutionPayload = "{}",
                IdempotencyKey = idempotencyKey,
            };

        public OperationApprovalReplayMapping MapReplay(OperationGatewayRequest request)
            => new() { Request = Request() };
    }
}

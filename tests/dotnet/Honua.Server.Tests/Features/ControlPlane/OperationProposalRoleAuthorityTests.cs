// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.ControlPlane;

public sealed class OperationProposalRoleAuthorityTests
{
    private const string OidcActor = "oidc:subject:https%3A%2F%2Fidp.example.test:agent-user-1";
    private const string MtlsActor = "clientcert:thumbprint:ABCDEF0123456789";

    [UnitTest]
    [SecurityTest]
    public async Task ResolveReplayRolesAsync_OidcAgentWithNonAgentRoles_PreservesAllRolesForDenyAndAllowEvaluation()
    {
        var proposal = CreateProposal(
            requestedBy: OidcActor,
            requestedByAgent: OidcActor,
            requestedByRoles: ["admin", "contractor", "tenant-editor", "agent"]);
        await using var services = new ServiceCollection().BuildServiceProvider();

        var roles = await OperationProposalRoleAuthority.ResolveReplayRolesAsync(
            new ProposalReplayRoleContext(proposal, ApiKeyAuthority: null, services),
            CancellationToken.None);

        roles.Should().BeEquivalentTo(["admin", "contractor", "tenant-editor", AgentApprovalRule.AgentRole]);

        // Role-scoped Deny must match on replay instead of falling through to Allow.
        var pdp = new ConfigurableOperationPolicyDecisionPoint(
            Options.Create(new OperationPolicyOptions
            {
                Enabled = true,
                Rules =
                [
                    new OperationPolicyRule
                    {
                        OperationId = "dataset.stage.import",
                        Role = "contractor",
                        Decision = PolicyDecisionKind.Deny,
                        Reason = "contractors cannot import datasets",
                    },
                ],
                DefaultDecision = PolicyDecisionKind.Allow,
            }));

        var decision = await pdp.EvaluateAsync(
            BuildImportDescriptor(),
            new OperationRequest { OperationId = "dataset.stage.import", DryRun = true },
            new OperationPolicyContext { PrincipalId = OidcActor, Roles = roles });

        decision.Kind.Should().Be(PolicyDecisionKind.Deny);
    }

    private static OperationDescriptor BuildImportDescriptor() => new()
    {
        OperationId = "dataset.stage.import",
        ProviderId = "test",
        Title = "Import",
        Description = "Import",
        Category = "import",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ResourceScope,
            SideEffectClass = OperationSideEffectClass.MutatesData,
            Determinism = OperationDeterminism.RuntimeDynamic,
            SupportsDryRun = false,
        },
        InputSchema = [],
        OutputSchema = [],
    };

    [UnitTest]
    [SecurityTest]
    public async Task ResolveReplayRolesAsync_ManagedOidcProposer_IntersectsSealedAndCurrentRolesSoRevocationNarrowsAndAdditionsNeverWiden()
    {
        var membershipSource = Substitute.For<IPrincipalMembershipSource>();
        membershipSource.ResolveMembershipAsync("agent-user-1", "https://idp.example.test", Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership
            {
                PrincipalId = "agent-user-1",
                IsActive = true,
                Roles = ["tenant-editor", "platform-super-admin"],
            });
        await using var services = new ServiceCollection()
            .AddSingleton(membershipSource)
            .BuildServiceProvider();
        var proposal = CreateProposal(
            requestedBy: OidcActor,
            requestedByAgent: OidcActor,
            requestedByRoles: ["admin", "tenant-editor"]);

        var roles = await OperationProposalRoleAuthority.ResolveReplayRolesAsync(
            new ProposalReplayRoleContext(proposal, ApiKeyAuthority: null, services),
            CancellationToken.None);

        roles.Should().BeEquivalentTo(["tenant-editor", AgentApprovalRule.AgentRole],
            "revoked 'admin' must be dropped and post-proposal 'platform-super-admin' must not be added");
    }

    [UnitTest]
    [SecurityTest]
    public async Task ResolveReplayRolesAsync_DeactivatedManagedProposer_FailsClosed()
    {
        var membershipSource = Substitute.For<IPrincipalMembershipSource>();
        membershipSource.ResolveMembershipAsync("agent-user-1", "https://idp.example.test", Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership
            {
                PrincipalId = "agent-user-1",
                IsActive = false,
                Roles = ["admin"],
            });
        await using var services = new ServiceCollection()
            .AddSingleton(membershipSource)
            .BuildServiceProvider();
        var proposal = CreateProposal(
            requestedBy: OidcActor,
            requestedByAgent: OidcActor,
            requestedByRoles: ["admin"]);

        var act = () => OperationProposalRoleAuthority.ResolveReplayRolesAsync(
            new ProposalReplayRoleContext(proposal, ApiKeyAuthority: null, services),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer active*");
    }

    [UnitTest]
    [SecurityTest]
    public async Task ResolveReplayRolesAsync_MtlsProposer_PreservesSealedNonAgentRoles()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var proposal = CreateProposal(
            requestedBy: MtlsActor,
            requestedByAgent: null,
            requestedByRoles: ["admin", "gis-publisher"]);

        var roles = await OperationProposalRoleAuthority.ResolveReplayRolesAsync(
            new ProposalReplayRoleContext(proposal, ApiKeyAuthority: null, services),
            CancellationToken.None);

        roles.Should().BeEquivalentTo(["admin", "gis-publisher"]);
    }

    [UnitTest]
    [SecurityTest]
    public async Task ResolveReplayRolesAsync_ApiKeyProposer_IntersectsSealedRolesAndNeverWidensOrGrantsFullAdminToAgentKey()
    {
        var store = new InMemoryAdminApiKeyStore();
        var keyAuthority = new OperationProposerApiKeyAuthority(TimeProvider.System, store);
        var adminAgentKey = await store.CreateAsync(
            "agent-admin", ["admin:write", "agent"], DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
        var actor = $"apikey:api-key:{adminAgentKey.Record.Id:D}";
        await using var services = new ServiceCollection().BuildServiceProvider();

        // Sealed with admin at proposal time -> narrowed to scoped-admin-key + agent on replay.
        var validProposal = CreateProposal(actor, actor, ["admin"]);
        var validRoles = await OperationProposalRoleAuthority.ResolveReplayRolesAsync(
            new ProposalReplayRoleContext(validProposal, keyAuthority, services),
            CancellationToken.None);
        validRoles.Should().BeEquivalentTo([AdminApiKeyPermission.ScopedAdminRole, AgentApprovalRule.AgentRole]);

        // Proposal sealed with a narrower key role cannot widen to scoped-admin-key even if current key is broader.
        var narrowerProposal = CreateProposal(actor, actor, [LayerScopedWriteKey.ScopedKeyRole]);
        var narrowedRoles = await OperationProposalRoleAuthority.ResolveReplayRolesAsync(
            new ProposalReplayRoleContext(narrowerProposal, keyAuthority, services),
            CancellationToken.None);
        narrowedRoles.Should().BeEquivalentTo([AgentApprovalRule.AgentRole]);
    }

    [UnitTest]
    [SecurityTest]
    public void HumanApprovalBindingDigest_ChangesWhenRequestedByRolesChange()
    {
        var original = CreateProposal(OidcActor, OidcActor, ["admin", "contractor"]);
        var tampered = original with { RequestedByRoles = ["admin"] };

        var originalDigest = OperationHumanApprovalAuthority.ComputeBindingDigest(original);
        var tamperedDigest = OperationHumanApprovalAuthority.ComputeBindingDigest(tampered);

        tamperedDigest.Should().NotBe(originalDigest);
    }

    private static OperationProposal CreateProposal(
        string requestedBy,
        string? requestedByAgent,
        IReadOnlyList<string> requestedByRoles)
    {
        var now = DateTimeOffset.UtcNow;
        return new OperationProposal
        {
            ProposalId = "proposal-role-test",
            TenantId = "tenant-a",
            OperationId = "dataset.stage.import",
            Kind = OperationClass.DataImport,
            Status = OperationProposalStatus.Executing,
            RequestedBy = requestedBy,
            RequestedByAgent = requestedByAgent,
            RequestedByRoles = requestedByRoles,
            Plan = new OperationProposalPlan { Summary = "import" },
            SealedPlanHash = "hash-1",
            CreatedAt = now,
            UpdatedAt = now,
        };
    }
}

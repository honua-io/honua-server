// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsPublishing;

// A publish proposal pinned to a service and folder that have since changed cannot succeed: it is
// settled as rejected with the re-proposal reason, so it leaves the queue and the agent is told why.
// Changes elsewhere in the catalog leave it approvable.
public sealed class ServicePublishProposalFreshnessTests
{
    private readonly ILayerPublishingService _publishing =
        Substitute.For<ILayerPublishingService, ILayerPublicationScopeReader>();
    private readonly IOperationGateway _gateway = Substitute.For<IOperationGateway>();
    private readonly IServiceProvider _services = Substitute.For<IServiceProvider>();

    public ServicePublishProposalFreshnessTests()
    {
        ((ILayerPublicationScopeReader)_publishing).ReadPublicationScopeAsync(
                new LayerPublicationTarget("parcels", "folder-1"), Arg.Any<CancellationToken>())
            .Returns("scope-7");
        _services.GetService(typeof(ILayerPublishingService)).Returns(_publishing);
        _services.GetService(typeof(IOperationGateway)).Returns(_gateway);
    }

    [UnitTest]
    public async Task ReadPinStateAsync_PinMatchesTarget_IsCurrent()
    {
        var state = await ServicePublishProposalFreshness.ReadPinStateAsync(
            Proposal("scope-7"), _services, CancellationToken.None);

        state.Should().Be(ServicePublishPinState.Current);
    }

    [UnitTest]
    public async Task ReadPinStateAsync_TargetChanged_IsStale()
    {
        var state = await ServicePublishProposalFreshness.ReadPinStateAsync(
            Proposal("scope-6"), _services, CancellationToken.None);

        state.Should().Be(ServicePublishPinState.Stale);
    }

    [UnitTest]
    public async Task ReadPinStateAsync_ProposalWithoutPin_IsStale()
    {
        var state = await ServicePublishProposalFreshness.ReadPinStateAsync(
            Proposal(pin: null), _services, CancellationToken.None);

        state.Should().Be(ServicePublishPinState.Stale);
    }

    [UnitTest]
    public async Task ReadPinStateAsync_ResolvedProposal_IsNotChecked()
    {
        var resolved = Proposal("scope-6") with { Status = OperationProposalStatus.Succeeded };

        var state = await ServicePublishProposalFreshness.ReadPinStateAsync(resolved, _services, CancellationToken.None);

        state.Should().Be(ServicePublishPinState.NotChecked);
        await ((ILayerPublicationScopeReader)_publishing).DidNotReceive()
            .ReadPublicationScopeAsync(Arg.Any<LayerPublicationTarget>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ReadPinStateAsync_OtherOperation_IsNotChecked()
    {
        var other = Proposal("scope-6") with { OperationId = "admin.config.change" };

        var state = await ServicePublishProposalFreshness.ReadPinStateAsync(other, _services, CancellationToken.None);

        state.Should().Be(ServicePublishPinState.NotChecked);
    }

    [UnitTest]
    public void FailedOnStalePin_RecordedFreshnessReason_IsTrue()
    {
        var failed = Proposal("scope-6");

        ServicePublishProposalFreshness.FailedOnStalePin(failed, "Failed", LayerPublicationBaseChanged.ProposalReason)
            .Should().BeTrue();
        ServicePublishProposalFreshness.FailedOnStalePin(failed, "Rejected", LayerPublicationBaseChanged.ProposalReason)
            .Should().BeTrue();
        ServicePublishProposalFreshness.FailedOnStalePin(failed, "Failed", "Operation actuation failed.")
            .Should().BeFalse();
        ServicePublishProposalFreshness.FailedOnStalePin(failed, "Succeeded", LayerPublicationBaseChanged.ProposalReason)
            .Should().BeFalse();
    }

    [UnitTest]
    public async Task SettleAsync_TargetChanged_RejectsWithTheReproposalReason()
    {
        var stale = Proposal("scope-6");
        var rejected = stale with
        {
            Status = OperationProposalStatus.Rejected,
            ResolutionReason = LayerPublicationBaseChanged.ProposalReason,
        };
        _gateway.RejectProposalAsync(stale.ProposalId, OperationSystemActors.PublicationTargetGuard,
                LayerPublicationBaseChanged.ProposalReason, Arg.Any<CancellationToken>())
            .Returns(rejected);

        var settled = await new ServicePublishProposalSettlement(_services).SettleAsync(stale, CancellationToken.None);

        settled.Should().BeSameAs(rejected);
    }

    [UnitTest]
    public async Task SettleAsync_TargetUnchanged_LeavesTheProposalAwaitingApproval()
    {
        var current = Proposal("scope-7");

        var settled = await new ServicePublishProposalSettlement(_services).SettleAsync(current, CancellationToken.None);

        settled.Should().BeSameAs(current);
        await _gateway.DidNotReceiveWithAnyArgs().RejectProposalAsync(default!, default!, default!, default);
    }

    [UnitTest]
    public async Task SettleAsync_RejectionFailsWhileStillAwaiting_IsNotSwallowed()
    {
        var stale = Proposal("scope-6");
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(stale.ProposalId, Arg.Any<CancellationToken>()).Returns(stale);
        _services.GetService(typeof(IOperationProposalStore)).Returns(store);
        _gateway.RejectProposalAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs<OperationProposal?>(_ => throw new InvalidOperationException("audit write failed"));

        var settle = () => new ServicePublishProposalSettlement(_services).SettleAsync(stale, CancellationToken.None);

        await settle.Should().ThrowAsync<InvalidOperationException>().WithMessage("audit write failed");
    }

    [UnitTest]
    public async Task SettleAsync_SomeoneResolvedItFirst_ReturnsTheirDecision()
    {
        var stale = Proposal("scope-6");
        var approved = stale with { Status = OperationProposalStatus.Submitted };
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(stale.ProposalId, Arg.Any<CancellationToken>()).Returns(approved);
        _services.GetService(typeof(IOperationProposalStore)).Returns(store);
        _gateway.RejectProposalAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs<OperationProposal?>(_ => throw new InvalidOperationException("cannot be rejected"));

        var settled = await new ServicePublishProposalSettlement(_services).SettleAsync(stale, CancellationToken.None);

        settled.Should().BeSameAs(approved);
    }

    private static OperationProposal Proposal(string? pin)
    {
        var payload = new ServicePublishApprovalPayload
        {
            ConnectionId = "conn-1",
            ServiceName = "parcels",
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels",
            Parameters = PublishParameters(pin),
        };
        var now = DateTimeOffset.UtcNow;
        return new OperationProposal
        {
            ProposalId = $"proposal-{Guid.NewGuid():N}",
            TenantId = "public",
            Kind = OperationClass.ServicePublish,
            Status = OperationProposalStatus.AwaitingApproval,
            OperationId = ServicePublishOperation.OperationId,
            Plan = new OperationProposalPlan
            {
                Summary = "Publish 'public.parcels' as layer 'Parcels'.",
                RiskLevel = ProposalRiskLevel.Medium,
                ExecutionPayload = JsonSerializer.Serialize(
                    payload, ServicePublishApprovalJsonContext.Default.ServicePublishApprovalPayload),
            },
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static Dictionary<string, string?> PublishParameters(string? pin)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["schema"] = "public",
            ["table"] = "parcels",
            ["layerName"] = "Parcels",
            ["folderId"] = "folder-1",
        };
        if (pin is not null)
        {
            parameters[ServicePublishMetadataPin.ScopeKey] = pin;
        }

        return parameters;
    }
}

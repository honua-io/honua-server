// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsPublishing;

public sealed class StylePresetProposalFreshnessTests
{
    private const string ServiceId = "svc-parcels";
    private const string ResourceId = "res-parcels";
    private const int StorageLayerId = 42;
    private const string PresetId = "style_red";
    private const string BeforeJson = """{"version":8,"sources":{},"layers":[{"id":"p","type":"fill","paint":{"fill-color":"#0000ff"}}]}""";
    private const string AfterJson = """{"version":8,"sources":{},"layers":[{"id":"p","type":"fill","paint":{"fill-color":"#ef2020"}}]}""";

    private readonly TestMetadataV2GraphProvider _graph;
    private readonly IStyleCatalog _catalog = Substitute.For<IStyleCatalog>();
    private readonly IOperationGateway _gateway = Substitute.For<IOperationGateway>();
    private readonly IOperationProposalStore _proposals = Substitute.For<IOperationProposalStore>();
    private readonly IServiceProvider _services;

    private StyleCatalogRecord[] _boundStyles =
    [
        new StyleCatalogRecord { StyleId = "style_blue", Title = "Blue", StyleVersion = 1, MapLibreStyleJson = BeforeJson },
    ];
    private StyleCatalogRecord? _presetStyle = new()
    {
        StyleId = PresetId,
        Title = "Red",
        StyleVersion = 1,
        MapLibreStyleJson = AfterJson,
    };

    public StylePresetProposalFreshnessTests()
    {
        _graph = new TestMetadataV2GraphBuilder()
            .AddResource(ResourceId, "Parcels")
            .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .AddService(ServiceId, "Parcels")
            .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: 0, storageBindingId: "bind-parcels")
            .BuildProvider();
        _catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>()).Returns(_ => _boundStyles);
        _catalog.GetStyleAsync(PresetId, Arg.Any<CancellationToken>()).Returns(_ => _presetStyle);

        _services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(_graph)
            .AddSingleton(_catalog)
            .AddSingleton(_gateway)
            .AddSingleton(_proposals)
            .BuildServiceProvider();
    }

    [UnitTest]
    public async Task ReadPinState_ReturnsCurrent_WhenLayerAndStylesMatchPin()
    {
        var proposal = await CreatePinnedProposalAsync();

        var state = await StylePresetProposalFreshness.ReadPinStateAsync(proposal, _services, CancellationToken.None);

        state.Should().Be(StylePresetPinState.Current);
    }

    [UnitTest]
    public async Task ReadPinState_ReturnsStale_WhenLayerBeforeStyleChanged()
    {
        var proposal = await CreatePinnedProposalAsync();
        _boundStyles =
        [
            new StyleCatalogRecord { StyleId = "style_green", Title = "Green", StyleVersion = 1, MapLibreStyleJson = BeforeJson },
        ];

        var state = await StylePresetProposalFreshness.ReadPinStateAsync(proposal, _services, CancellationToken.None);

        state.Should().Be(StylePresetPinState.Stale);
    }

    [UnitTest]
    public async Task ReadPinState_ReturnsStale_WhenPresetAfterStyleChanged()
    {
        var proposal = await CreatePinnedProposalAsync();
        _presetStyle = _presetStyle! with { StyleVersion = 2 };

        var state = await StylePresetProposalFreshness.ReadPinStateAsync(proposal, _services, CancellationToken.None);

        state.Should().Be(StylePresetPinState.Stale);
    }

    [UnitTest]
    public async Task ReadPinState_ReturnsStale_WhenPinMissing()
    {
        var payload = JsonSerializer.Serialize(new StylePresetApprovalPayload
        {
            Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["serviceId"] = ServiceId,
                ["serviceLayerIndex"] = "0",
                ["styleId"] = PresetId,
            },
        }, StylePresetApprovalJsonContext.Default.StylePresetApprovalPayload);
        var proposal = new OperationProposal
        {
            ProposalId = "prop-unpinned",
            OperationId = StylePresetOperation.OperationId,
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            RequestedBy = "ApiKey:api-key:11111111-1111-1111-1111-111111111111",
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            Plan = new OperationProposalPlan { ExecutionPayload = payload },
        };

        var state = await StylePresetProposalFreshness.ReadPinStateAsync(proposal, _services, CancellationToken.None);

        state.Should().Be(StylePresetPinState.Stale);
    }

    [UnitTest]
    public async Task Settlement_RejectsStaleStyleProposal_WithStyleTargetGuardActor()
    {
        var stale = await CreatePinnedProposalAsync();
        _presetStyle = _presetStyle! with { StyleVersion = 2 };
        var rejected = stale with
        {
            Status = OperationProposalStatus.Rejected,
            ResolvedBy = OperationSystemActors.StyleTargetGuard,
            ResolutionReason = StylePresetProposalTargetChanged.ProposalReason,
        };
        _gateway.RejectProposalAsync(
                stale.ProposalId,
                OperationSystemActors.StyleTargetGuard,
                StylePresetProposalTargetChanged.ProposalReason,
                Arg.Any<CancellationToken>())
            .Returns(rejected);

        var settled = await new CompositeOperationProposalSettlement(_services).SettleAsync(stale, CancellationToken.None);

        settled.Status.Should().Be(OperationProposalStatus.Rejected);
        settled.ResolvedBy.Should().Be(OperationSystemActors.StyleTargetGuard);
        settled.ResolutionReason.Should().Be(StylePresetProposalTargetChanged.ProposalReason);
        StylePresetProposalFreshness.FailedOnStalePin(settled, settled.Status.ToString(), settled.ResolutionReason)
            .Should().BeTrue();
    }

    [UnitTest]
    public async Task Settlement_LeavesCurrentStyleProposal_AwaitingApproval()
    {
        var current = await CreatePinnedProposalAsync();

        var settled = await new CompositeOperationProposalSettlement(_services).SettleAsync(current, CancellationToken.None);

        settled.Status.Should().Be(OperationProposalStatus.AwaitingApproval);
        await _gateway.DidNotReceiveWithAnyArgs().RejectProposalAsync(default!, default!, default!, default);
    }

    private async Task<OperationProposal> CreatePinnedProposalAsync()
    {
        var baseRequest = new OperationRequest
        {
            OperationId = StylePresetOperation.OperationId,
            Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["serviceId"] = ServiceId,
                ["serviceLayerIndex"] = "0",
                ["styleId"] = PresetId,
            },
        };
        var pin = await StylePresetPinResolver.ResolveAsync(_services, baseRequest, CancellationToken.None);
        var prepared = pin.ApplyTo(baseRequest);
        var mapped = new StylePresetApprovalMapper().Map(new OperationApprovalRequestContext
        {
            Descriptor = StylePresetOperation.BuildDescriptor(),
            Request = prepared,
            Context = new OperationPolicyContext { PrincipalId = "ApiKey:api-key:11111111-1111-1111-1111-111111111111" },
            Decision = new PolicyDecision { Kind = PolicyDecisionKind.RequireApproval, Reason = "agent approval" },
        });
        return new OperationProposal
        {
            ProposalId = "prop-style-freshness",
            OperationId = StylePresetOperation.OperationId,
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            RequestedBy = "ApiKey:api-key:11111111-1111-1111-1111-111111111111",
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            Plan = mapped.Plan!,
        };
    }
}

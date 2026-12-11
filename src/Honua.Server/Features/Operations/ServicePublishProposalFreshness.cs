// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Operations;

internal enum ServicePublishPinState
{
    NotChecked = 0,

    Current = 1,

    Stale = 2,
}

// Says whether a service.publish proposal can still succeed against the service and folder it pinned.
internal static class ServicePublishProposalFreshness
{
    // A replay that failed on its stale pin, or a proposal settled as stale before approval, needs a fresh proposal.
    public static bool FailedOnStalePin(OperationProposal proposal, string? status, string? resolutionReason)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return IsServicePublish(proposal)
            && status is nameof(OperationProposalStatus.Failed) or nameof(OperationProposalStatus.Rejected)
            && string.Equals(resolutionReason, LayerPublicationBaseChanged.ProposalReason, StringComparison.Ordinal);
    }

    // Before approval: compares the pinned target with the current one, the same check the approved replay makes.
    public static async Task<ServicePublishPinState> ReadPinStateAsync(
        OperationProposal proposal, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(services);
        if (!IsServicePublish(proposal)
            || proposal.Status is not OperationProposalStatus.AwaitingApproval
            || services.GetService<ILayerPublishingService>() is not ILayerPublicationScopeReader scopeReader
            || ReadRequest(proposal.Plan.ExecutionPayload) is not { } request)
        {
            return ServicePublishPinState.NotChecked;
        }

        if (ServicePublishMetadataPin.TryRead(request) is not { } pin)
        {
            // Approval would fail without a pin, so the proposal can only be re-proposed.
            return ServicePublishPinState.Stale;
        }

        var current = await scopeReader.ReadPublicationScopeAsync(ServicePublishMetadataPin.TargetOf(request), cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(current, pin, StringComparison.Ordinal)
            ? ServicePublishPinState.Current
            : ServicePublishPinState.Stale;
    }

    private static bool IsServicePublish(OperationProposal proposal)
        => string.Equals(proposal.OperationId, ServicePublishOperation.OperationId, StringComparison.Ordinal);

    private static OperationRequest? ReadRequest(string? executionPayload)
    {
        if (string.IsNullOrWhiteSpace(executionPayload))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(
                executionPayload, ServicePublishApprovalJsonContext.Default.ServicePublishApprovalPayload)?.ToOperationRequest();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Operations;

internal enum StylePresetPinState
{
    NotChecked = 0,

    Current = 1,

    Stale = 2,
}

// Says whether a style.apply-preset proposal still matches the target layer and before/after styles it pinned.
internal static class StylePresetProposalFreshness
{
    public static bool FailedOnStalePin(OperationProposal proposal, string? status, string? resolutionReason)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return IsStylePreset(proposal)
            && status is nameof(OperationProposalStatus.Failed) or nameof(OperationProposalStatus.Rejected)
            && string.Equals(resolutionReason, StylePresetProposalTargetChanged.ProposalReason, StringComparison.Ordinal);
    }

    public static async Task<StylePresetPinState> ReadPinStateAsync(
        OperationProposal proposal, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(services);
        if (!IsStylePreset(proposal)
            || proposal.Status is not OperationProposalStatus.AwaitingApproval
            || services.GetService<IMetadataV2GraphProvider>() is null
            || services.GetService<IStyleCatalog>() is null
            || ReadRequest(proposal.Plan.ExecutionPayload) is not { } request)
        {
            return StylePresetPinState.NotChecked;
        }

        try
        {
            StylePresetTargetPin.RequirePin(request);
            var current = await StylePresetPinResolver.ResolveAsync(services, request, cancellationToken)
                .ConfigureAwait(false);
            current.VerifyRequired(request);
            return StylePresetPinState.Current;
        }
        catch (ArgumentException)
        {
            return StylePresetPinState.Stale;
        }
    }

    private static bool IsStylePreset(OperationProposal proposal)
        => string.Equals(proposal.OperationId, StylePresetOperation.OperationId, StringComparison.Ordinal);

    private static OperationRequest? ReadRequest(string? executionPayload)
    {
        if (string.IsNullOrWhiteSpace(executionPayload))
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize(
                executionPayload, StylePresetApprovalJsonContext.Default.StylePresetApprovalPayload);
            return payload is null
                ? null
                : new OperationRequest
                {
                    OperationId = StylePresetOperation.OperationId,
                    Parameters = payload.Parameters,
                    DryRun = payload.DryRun,
                };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

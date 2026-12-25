// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;

namespace Honua.Server.Features.Admin.Services;

internal sealed partial class ReplicaConflictResolutionService
{
    private const string HiddenByLayerFilterMessage =
        "This feature no longer matches the published layer's filter, so the client edit cannot be applied through this layer. Resolve the conflict with keepServer to close it.";

    private sealed record ResolutionPreparationContext(
        ReplicaConflictRecord Claimed,
        ReplicaConflictResolutionPlan Plan,
        ReplicaConflictResolutionServiceRequest Request,
        Activity? Activity);

    private sealed record PreparedResolution(
        ReplicaConflictRecord Claimed,
        ReplicaConflictResolutionPlan Plan,
        string? ExpectedStateToken,
        bool ExpectedRowAbsent,
        ReplicaConflictResolutionResult? EarlyResult);

    private static bool IsKeepServerAction(ReplicaConflictResolutionAction action)
        => action is ReplicaConflictResolutionAction.KeepServer or ReplicaConflictResolutionAction.RejectClient;

    private static ReplicaConflictResolutionPlan NoWritePlan()
        => new(
            ReplicaConflictResolutionEffect.None,
            FeatureStateJson: null,
            CommittedNewServerState: false,
            ReplicaConflictResolutionRejection.None,
            RejectionMessage: null);

    private async Task<PreparedResolution> PrepareResolutionPlanAsync(
        ResolutionPreparationContext ctx,
        CancellationToken cancellationToken)
    {
        var claimed = ctx.Claimed;
        var plan = ctx.Plan;
        string? expectedStateToken = null;
        var expectedRowAbsent = false;
        var tokenPersisted = true;
        bool stale;
        try
        {
            if (_applier is not null &&
                plan.Effect != ReplicaConflictResolutionEffect.None &&
                claimed.StorageLayerId is { } tokenLayerId)
            {
                var captured = await CapturePreWriteTokenAsync(ctx, tokenLayerId, cancellationToken)
                    .ConfigureAwait(false);
                if (captured.EarlyResult is not null || captured.Plan.Effect == ReplicaConflictResolutionEffect.None)
                {
                    return captured;
                }

                claimed = captured.Claimed;
                expectedStateToken = captured.ExpectedStateToken;
                expectedRowAbsent = captured.ExpectedRowAbsent;
                tokenPersisted = true;
            }

            stale = await IsStaleAndVisibleAsync(claimed, plan, ctx.Request.Action, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claimed, CancellationToken.None).ConfigureAwait(false);
            ctx.Activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }

        if (!tokenPersisted)
        {
            return ClaimLost(claimed, plan, ctx.Activity);
        }

        return stale
            ? await RejectStaleResolutionAsync(claimed, plan, ctx.Activity).ConfigureAwait(false)
            : new(claimed, plan, expectedStateToken, expectedRowAbsent, EarlyResult: null);
    }

    private async Task<PreparedResolution> CapturePreWriteTokenAsync(
        ResolutionPreparationContext ctx,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        var snapshot = await _applier!
            .CaptureStateTokenAsync(RowOf(ctx.Claimed, storageLayerId), cancellationToken)
            .ConfigureAwait(false);
        if (snapshot.HiddenByLayerFilter)
        {
            return await ResolveHiddenRowAsync(ctx.Claimed, ctx.Request, ctx.Activity).ConfigureAwait(false);
        }

        var tokenPersisted = await PersistPreWriteTokenAsync(ctx.Claimed, ctx.Request, snapshot)
            .ConfigureAwait(false);
        var updated = ctx.Claimed with
        {
            PreWriteStateToken = snapshot.StateToken,
            PreWriteRowAbsent = !snapshot.Exists,
        };
        return tokenPersisted
            ? new(updated, ctx.Plan, snapshot.StateToken, !snapshot.Exists, EarlyResult: null)
            : ClaimLost(updated, ctx.Plan, ctx.Activity);
    }

    private async Task<bool> IsStaleAndVisibleAsync(
        ReplicaConflictRecord claimed,
        ReplicaConflictResolutionPlan plan,
        ReplicaConflictResolutionAction action,
        CancellationToken cancellationToken)
    {
        if (action == ReplicaConflictResolutionAction.Defer ||
            !await HasPostConflictEditAsync(claimed, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (plan.Effect == ReplicaConflictResolutionEffect.None &&
            IsKeepServerAction(action) &&
            _applier is not null &&
            claimed.StorageLayerId is { } hiddenLayerId)
        {
            var snapshot = await _applier
                .CaptureStateTokenAsync(RowOf(claimed, hiddenLayerId), cancellationToken)
                .ConfigureAwait(false);
            return !snapshot.HiddenByLayerFilter;
        }

        return true;
    }

    private PreparedResolution ClaimLost(
        ReplicaConflictRecord claimed,
        ReplicaConflictResolutionPlan plan,
        Activity? activity)
    {
        Log.ResolutionClaimLost(_logger, claimed.ConflictId);
        activity?.SetStatus(ActivityStatusCode.Error, "claim-lost");
        return new(claimed, plan, claimed.PreWriteStateToken, claimed.PreWriteRowAbsent == true,
            Failure(ReplicaConflictResolutionStatus.AlreadyResolved, message: null));
    }

    private async Task<PreparedResolution> RejectStaleResolutionAsync(
        ReplicaConflictRecord claimed,
        ReplicaConflictResolutionPlan plan,
        Activity? activity)
    {
        await ReleaseClaimAsync(claimed, CancellationToken.None).ConfigureAwait(false);
        if (claimed.ClientEditOutcomeUnknown)
        {
            await RebaselineAsync(claimed, CancellationToken.None).ConfigureAwait(false);
        }

        Log.ResolutionStale(_logger, claimed.ConflictId, claimed.ServiceId, claimed.LayerId, claimed.ObjectId);
        activity?.SetStatus(ActivityStatusCode.Error, "stale");
        return new(claimed, plan, claimed.PreWriteStateToken, claimed.PreWriteRowAbsent == true,
            Failure(
                ReplicaConflictResolutionStatus.Stale,
                "This feature was edited after the conflict was recorded, so applying the conflict-time resolution would overwrite that newer edit. Re-review the conflict against the current server state."));
    }

    private async Task<PreparedResolution> ResolveHiddenRowAsync(
        ReplicaConflictRecord claimed,
        ReplicaConflictResolutionServiceRequest request,
        Activity? activity)
    {
        if (IsKeepServerAction(request.Action))
        {
            return new(claimed, NoWritePlan(), null, false, EarlyResult: null);
        }

        await ReleaseClaimAsync(claimed, CancellationToken.None).ConfigureAwait(false);
        activity?.SetStatus(ActivityStatusCode.Error, "hidden-by-layer-filter");
        return new(claimed, NoWritePlan(), null, false,
            Failure(ReplicaConflictResolutionStatus.NotApplicable, HiddenByLayerFilterMessage));
    }

    private Task<bool> PersistPreWriteTokenAsync(
        ReplicaConflictRecord claimed,
        ReplicaConflictResolutionServiceRequest request,
        ReplicaConflictRowSnapshot snapshot)
        => _conflictRepository.TryUpdateFinalizationStateAsync(
            new ReplicaConflictFinalizationUpdate(
                claimed.ConflictId,
                request.Actor,
                request.Action,
                claimed.ResolvedAt ?? default,
                WriteCommitted: null,
                ResolvedServerGeneration: null,
                Finalized: null,
                PreWriteStateToken: snapshot.StateToken,
                PreWriteRowAbsent: !snapshot.Exists),
            CancellationToken.None);
}

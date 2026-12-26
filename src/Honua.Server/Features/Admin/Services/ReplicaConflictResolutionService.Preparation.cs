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

    private enum RowPresenceExpectation
    {
        Present,
        Absent,
    }

    private sealed class ResolutionPreparationContext
    {
        public required ReplicaConflictRecord Claimed { get; init; }
        public required ReplicaConflictResolutionPlan Plan { get; init; }
        public required ReplicaConflictResolutionServiceRequest Request { get; init; }
        public Activity? Activity { get; init; }
    }

    private sealed class PreparedResolution
    {
        public required ReplicaConflictRecord Claimed { get; init; }
        public required ReplicaConflictResolutionPlan Plan { get; init; }
        public string? ExpectedStateToken { get; init; }
        public RowPresenceExpectation ExpectedRowPresence { get; init; }
        public ReplicaConflictResolutionResult? EarlyResult { get; init; }
        public bool ExpectedRowAbsent => ExpectedRowPresence == RowPresenceExpectation.Absent;
    }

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
        var candidate = new PreparedResolution
        {
            Claimed = ctx.Claimed,
            Plan = ctx.Plan,
        };
        try
        {
            if (_applier is not null &&
                ctx.Plan.Effect != ReplicaConflictResolutionEffect.None &&
                ctx.Claimed.StorageLayerId is { } tokenLayerId)
            {
                candidate = await CapturePreWriteTokenAsync(ctx, tokenLayerId, cancellationToken)
                    .ConfigureAwait(false);
                if (candidate.EarlyResult is not null || candidate.Plan.Effect == ReplicaConflictResolutionEffect.None)
                {
                    return candidate;
                }
            }

            return await CheckStalenessAsync(ctx, candidate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(candidate.Claimed, CancellationToken.None).ConfigureAwait(false);
            ctx.Activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    private async Task<PreparedResolution> CheckStalenessAsync(
        ResolutionPreparationContext ctx,
        PreparedResolution candidate,
        CancellationToken cancellationToken)
    {
        var stale = await IsStaleAndVisibleAsync(ctx, candidate.Claimed, cancellationToken).ConfigureAwait(false);
        return stale
            ? await RejectStaleResolutionAsync(candidate.Claimed, candidate.Plan, ctx.Activity).ConfigureAwait(false)
            : candidate;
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
            ? new PreparedResolution
            {
                Claimed = updated,
                Plan = ctx.Plan,
                ExpectedStateToken = snapshot.StateToken,
                ExpectedRowPresence = snapshot.Exists ? RowPresenceExpectation.Present : RowPresenceExpectation.Absent,
            }
            : ClaimLost(updated, ctx.Plan, ctx.Activity);
    }

    private async Task<bool> IsStaleAndVisibleAsync(
        ResolutionPreparationContext ctx,
        ReplicaConflictRecord claimed,
        CancellationToken cancellationToken)
    {
        var action = ctx.Request.Action;
        if (action == ReplicaConflictResolutionAction.Defer ||
            !await HasPostConflictEditAsync(claimed, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (ctx.Plan.Effect == ReplicaConflictResolutionEffect.None &&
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
        return new PreparedResolution
        {
            Claimed = claimed,
            Plan = plan,
            ExpectedStateToken = claimed.PreWriteStateToken,
            ExpectedRowPresence = claimed.PreWriteRowAbsent == true ? RowPresenceExpectation.Absent : RowPresenceExpectation.Present,
            EarlyResult = Failure(ReplicaConflictResolutionStatus.AlreadyResolved, message: null),
        };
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
        return new PreparedResolution
        {
            Claimed = claimed,
            Plan = plan,
            ExpectedStateToken = claimed.PreWriteStateToken,
            ExpectedRowPresence = claimed.PreWriteRowAbsent == true ? RowPresenceExpectation.Absent : RowPresenceExpectation.Present,
            EarlyResult = Failure(
                ReplicaConflictResolutionStatus.Stale,
                "This feature was edited after the conflict was recorded, so applying the conflict-time resolution would overwrite that newer edit. Re-review the conflict against the current server state."),
        };
    }

    private async Task<PreparedResolution> ResolveHiddenRowAsync(
        ReplicaConflictRecord claimed,
        ReplicaConflictResolutionServiceRequest request,
        Activity? activity)
    {
        if (IsKeepServerAction(request.Action))
        {
            return new PreparedResolution
            {
                Claimed = claimed,
                Plan = NoWritePlan(),
            };
        }

        await ReleaseClaimAsync(claimed, CancellationToken.None).ConfigureAwait(false);
        activity?.SetStatus(ActivityStatusCode.Error, "hidden-by-layer-filter");
        return new PreparedResolution
        {
            Claimed = claimed,
            Plan = NoWritePlan(),
            EarlyResult = Failure(ReplicaConflictResolutionStatus.NotApplicable, HiddenByLayerFilterMessage),
        };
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

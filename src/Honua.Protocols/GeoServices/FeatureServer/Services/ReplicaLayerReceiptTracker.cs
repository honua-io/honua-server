// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// Records each layer as soon as its edits return, before the sync service moves on, so a request cut
// off by the client or a timeout leaves a receipt for every layer that committed.
internal sealed class ReplicaLayerReceiptTracker(
    FeatureServerReplicaEditApplier applier,
    ReplicaUploadLayerReceipts receipts)
{
    private const string LayerInFlightMessage =
        "Edits for this layer from an identical upload are still being applied. Retry after it completes.";

    private EditReceiptClaim? _claim;

    // Committed together with the edits of the layer that is being applied.
    internal EditReceipt? ReceiptFor(int publicLayerId, Func<ApplyEditsResponse, ReplicaUploadLayerReceipts.LayerOutcome> describe)
        => _claim is { } claim
            ? new EditReceipt(claim, response => receipts.Encode(publicLayerId, describe(response)))
            : null;

    // True while a layer's edits may have committed without a receipt; the upload key stays reserved then.
    internal bool HasUnrecordedDispatch { get; private set; }

    internal async Task<ReplicaLayerApplyResult> ExecuteAsync(
        int publicLayerId,
        Func<Task<ReplicaLayerApplyResult>> apply,
        CancellationToken cancellationToken)
    {
        var reservation = await receipts.TryReserveAsync(publicLayerId, cancellationToken).ConfigureAwait(false);
        if (reservation is null)
        {
            return new ReplicaLayerApplyResult(publicLayerId, 0, 0, 0, Failed: true, FailureMessage: LayerInFlightMessage)
            {
                FailureDetails = [LayerInFlightMessage]
            };
        }

        _claim = receipts.ClaimReceipt(publicLayerId, reservation);
        var priorUnrecorded = HasUnrecordedDispatch;
        HasUnrecordedDispatch = true;
        ReplicaLayerApplyResult result;
        try
        {
            result = await apply().ConfigureAwait(false);
        }
        catch
        {
            if (!applier.LastApplyDispatched)
            {
                HasUnrecordedDispatch = priorUnrecorded;
                await receipts.ReleaseAsync(publicLayerId, reservation).ConfigureAwait(false);
            }

            throw;
        }

        return await FinalizeLayerAsync(publicLayerId, reservation, (result, priorUnrecorded)).ConfigureAwait(false);
    }

    private async Task<ReplicaLayerApplyResult> FinalizeLayerAsync(
        int publicLayerId,
        string reservation,
        (ReplicaLayerApplyResult Result, bool PriorUnrecorded) state)
    {
        var (result, priorUnrecorded) = state;
        if (CommittedAnyRow(result))
        {
            var addResults = applier.AddResults.LastOrDefault(layer => layer.Id == publicLayerId);
            var editResults = applier.LayerEditResults.LastOrDefault(layer => layer.Id == publicLayerId);
            var recorded = await receipts.RecordAsync(publicLayerId, reservation, new(result, addResults, editResults)).ConfigureAwait(false);
            HasUnrecordedDispatch = priorUnrecorded || !recorded;
            return result;
        }

        await receipts.ReleaseAsync(publicLayerId, reservation).ConfigureAwait(false);
        HasUnrecordedDispatch = priorUnrecorded;
        return result;
    }

    private static bool CommittedAnyRow(ReplicaLayerApplyResult result)
        => result.AppliedAdds + result.AppliedUpdates + result.AppliedDeletes > 0 ||
           !result.IndeterminateEditIndexes.IsDefaultOrEmpty;
}

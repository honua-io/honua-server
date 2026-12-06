// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// Records each layer as soon as its edits return, before the sync service moves on, so a request cut
// off by the client or a timeout leaves a receipt for every layer that committed.
internal sealed class ReceiptedReplicaEditApplier : IReplicaEditApplier
{
    private const string LayerInFlightMessage =
        "Edits for this layer from an identical upload are still being applied. Retry after it completes.";

    private readonly FeatureServerReplicaEditApplier _inner;
    private readonly ReplicaUploadLayerReceipts _receipts;

    internal ReceiptedReplicaEditApplier(FeatureServerReplicaEditApplier inner, ReplicaUploadLayerReceipts receipts)
    {
        _inner = inner;
        _receipts = receipts;
    }

    // True while a layer's edits may have committed without a receipt; the upload key stays reserved then.
    internal bool HasUnrecordedDispatch { get; private set; }

    public async Task<ReplicaLayerApplyResult> ApplyAsync(
        string serviceId,
        int publicLayerId,
        ImmutableArray<ReplicaUploadEdit> edits,
        bool rollbackOnFailure,
        ImmutableArray<FeatureEditPrecondition> preconditions = default,
        CancellationToken cancellationToken = default)
    {
        var reservation = await _receipts.TryReserveAsync(publicLayerId, cancellationToken).ConfigureAwait(false);
        if (reservation is null)
        {
            return new ReplicaLayerApplyResult(publicLayerId, 0, 0, 0, Failed: true, FailureMessage: LayerInFlightMessage)
            {
                FailureDetails = [LayerInFlightMessage]
            };
        }

        HasUnrecordedDispatch = true;
        ReplicaLayerApplyResult result;
        try
        {
            result = await _inner.ApplyAsync(
                serviceId, publicLayerId, edits, rollbackOnFailure, preconditions, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (!_inner.LastApplyDispatched)
            {
                HasUnrecordedDispatch = false;
                await _receipts.ReleaseAsync(publicLayerId, reservation).ConfigureAwait(false);
            }

            throw;
        }

        if (CommittedAnyRow(result))
        {
            var addResults = _inner.AddResults.LastOrDefault(layer => layer.Id == publicLayerId);
            HasUnrecordedDispatch = !await _receipts.RecordAsync(publicLayerId, reservation, new(result, addResults)).ConfigureAwait(false);
            return result;
        }

        await _receipts.ReleaseAsync(publicLayerId, reservation).ConfigureAwait(false);
        HasUnrecordedDispatch = false;
        return result;
    }

    private static bool CommittedAnyRow(ReplicaLayerApplyResult result)
        => result.AppliedAdds + result.AppliedUpdates + result.AppliedDeletes > 0 ||
           !result.IndeterminateEditIndexes.IsDefaultOrEmpty;
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed class FeatureServerReplicaEditApplier : IReplicaEditApplier
{
    private readonly FeatureServerEditsHandler _editsHandler;
    private readonly EditLimits _editLimits;
    private readonly List<ServiceLayerEditResult> _addResults = [];
    private readonly List<ServiceLayerEditResult> _layerEditResults = [];
    private bool _trackingLayer;

    public FeatureServerReplicaEditApplier(FeatureServerEditsHandler editsHandler, EditLimits editLimits)
    {
        _editsHandler = editsHandler ?? throw new ArgumentNullException(nameof(editsHandler));
        _editLimits = editLimits;
    }

    public IReadOnlyList<ServiceLayerEditResult> AddResults => _addResults;

    public IReadOnlyList<ServiceLayerEditResult> LayerEditResults => _layerEditResults;

    public bool LastApplyDispatched { get; private set; }

    public bool StoppedByUnavailableDatabase { get; private set; }

    internal ReplicaLayerReceiptTracker? ReceiptTracker { get; set; }

    public async Task<ReplicaLayerApplyResult> ApplyAsync(ReplicaLayerEditBatch batch, CancellationToken cancellationToken = default)
    {
        var publicLayerId = batch.PublicLayerId;
        var edits = batch.Edits;
        if (ReceiptTracker is not null && !_trackingLayer)
        {
            return await ExecuteTrackedAsync(
                publicLayerId,
                () => ApplyAsync(batch, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        LastApplyDispatched = false;
        if (edits.IsDefaultOrEmpty)
        {
            return new ReplicaLayerApplyResult(publicLayerId, 0, 0, 0, Failed: false, FailureMessage: null);
        }

        var partitioned = PartitionEdits(edits);
        if (partitioned is null)
        {
            return new ReplicaLayerApplyResult(
                publicLayerId, 0, 0, 0, Failed: true,
                FailureMessage: "Uploaded replica edit payload did not match its operation kind.");
        }

        var request = new ApplyEditsRequest
        {
            Adds = partitioned.Adds.Count > 0 ? partitioned.Adds.ToArray() : null,
            Updates = partitioned.Updates.Count > 0 ? partitioned.Updates.ToArray() : null,
            Deletes = partitioned.Deletes.Count > 0 ? partitioned.Deletes.ToArray() : null,
            RollbackOnFailure = batch.RollbackOnFailure,
            RollbackOnFailureExplicitlySet = true,
            // Server-side only: binds the rows detection judged non-conflicting to the state it saw.
            Preconditions = batch.Preconditions,
        };

        using var evidenceScope = FeatureOperationEvidenceScope.Begin();
        LastApplyDispatched = true;
        var writeOutcome = new EditWriteOutcome { Receipt = LayerReceipt(batch, partitioned) };
        var editResult = await _editsHandler.HandleApplyEditsAsync(
            batch.ServiceId,
            publicLayerId,
            request,
            _editLimits,
            new ApplyEditsIdempotencyChoice(null) { WriteOutcome = writeOutcome },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        StoppedByUnavailableDatabase |= writeOutcome.StoppedByUnavailableDatabase;

        if (editResult is not JsonHttpResult<ApplyEditsResponse> { Value: { } response })
        {
            // The shared handler returned an error result (validation/auth/etc.). Report the layer as
            // failed; the synchronize adapter maps this to a bad-request without leaking internals.
            return new ReplicaLayerApplyResult(
                publicLayerId, 0, 0, 0, Failed: true,
                FailureMessage: "Uploaded replica edits failed to apply.",
                IndeterminateEditIndexes: writeOutcome.MayHaveCommitted ? [.. Enumerable.Range(0, edits.Length)] : [])
            {
                FailureDetails = ReplicaEditFailureDetails.FromErrorResult(editResult)
            };
        }

        if (AddResultsOf(publicLayerId, response) is { } addResults)
        {
            _addResults.Add(addResults);
        }

        _layerEditResults.Add(EditResultsOf(publicLayerId, response));
        return DescribeLayer(batch, partitioned, response);
    }

    private EditReceipt? LayerReceipt(ReplicaLayerEditBatch batch, PartitionedEdits partitioned)
        => ReceiptTracker?.ReceiptFor(batch.PublicLayerId, response => new ReplicaUploadLayerReceipts.LayerOutcome(
            DescribeLayer(batch, partitioned, response),
            AddResultsOf(batch.PublicLayerId, response),
            EditResultsOf(batch.PublicLayerId, response)));

    private static ServiceLayerEditResult EditResultsOf(int publicLayerId, ApplyEditsResponse response)
        => new()
        {
            Id = publicLayerId,
            AddResults = response.AddResults,
            UpdateResults = response.UpdateResults,
            DeleteResults = response.DeleteResults,
        };

    private static ServiceLayerEditResult? AddResultsOf(int publicLayerId, ApplyEditsResponse response)
        => response.AddResults is { Length: > 0 } addResults
            ? new ServiceLayerEditResult { Id = publicLayerId, AddResults = addResults }
            : null;

    private static ReplicaLayerApplyResult DescribeLayer(
        ReplicaLayerEditBatch batch,
        PartitionedEdits partitioned,
        ApplyEditsResponse response)
    {
        var withheldEditsFailure = batch.WithheldEditsFailure;
        var appliedAdds = CountSuccessful(response.AddResults);
        var appliedUpdates = CountSuccessful(response.UpdateResults);
        var appliedDeletes = CountSuccessful(response.DeleteResults);
        var failed = withheldEditsFailure is not null
            || !response.Success
            || HasFailure(response.AddResults)
            || HasFailure(response.UpdateResults)
            || HasFailure(response.DeleteResults);

        var evidence = ImmutableArray.CreateBuilder<ImmutableArray<FeatureOperationEvidence>>(batch.Edits.Length);
        evidence.Count = batch.Edits.Length;
        AppendOperationEvidence(evidence, response.AddResults, partitioned.AddSlots);
        AppendOperationEvidence(evidence, response.UpdateResults, partitioned.UpdateSlots);
        AppendOperationEvidence(evidence, response.DeleteResults, partitioned.DeleteSlots);

        return new ReplicaLayerApplyResult(
            batch.PublicLayerId,
            appliedAdds,
            appliedUpdates,
            appliedDeletes,
            Failed: failed,
            FailureMessage: withheldEditsFailure ?? (failed ? "Uploaded replica edits failed to apply." : null),
            CommittedEditIndexes: CollectEditIndexes(response, new EditSlotSets([], partitioned.UpdateSlots, partitioned.DeleteSlots)),
            IndeterminateEditIndexes: CollectEditIndexes(response, new EditSlotSets(partitioned.AddSlots, partitioned.UpdateSlots, partitioned.DeleteSlots), committed: false))
        {
            OperationEvidence = evidence.ToImmutable(),
            FailureDetails = withheldEditsFailure is null
                ? failed ? ReplicaEditFailureDetails.FromResponse(response) : []
                : [.. ReplicaEditFailureDetails.FromResponse(response), withheldEditsFailure]
        };
    }

    internal readonly record struct EditSlotSets(List<int> AddSlots, List<int> UpdateSlots, List<int> DeleteSlots);

    // With rollbackOnFailure=false an indeterminate row is neither committed nor failed, because recording it as unapplied makes a later keep-server skip an overwrite that may already be in place.
    internal static ImmutableArray<int> CollectEditIndexes(
        ApplyEditsResponse response,
        EditSlotSets slotSets,
        bool committed = true)
    {
        var slotsOut = ImmutableArray.CreateBuilder<int>();
        Append(response.AddResults, slotSets.AddSlots);
        Append(response.UpdateResults, slotSets.UpdateSlots);
        Append(response.DeleteResults, slotSets.DeleteSlots);
        return slotsOut.ToImmutable();

        void Append(EditResult[]? results, List<int> slots)
        {
            if (results is null)
            {
                return;
            }

            var count = Math.Min(results.Length, slots.Count);
            for (var index = 0; index < count; index++)
            {
                var result = results[index];
                var matches = committed
                    ? result.Success
                    : !result.Success && result.Error?.Code == GeoServicesEditErrorCodes.CommitOutcomeUnknown;
                if (matches)
                {
                    slotsOut.Add(slots[index]);
                }
            }
        }
    }

    private static void AppendOperationEvidence(
        ImmutableArray<ImmutableArray<FeatureOperationEvidence>>.Builder evidence,
        EditResult[]? results,
        List<int> slots)
    {
        if (results is null)
        {
            return;
        }

        for (var index = 0; index < Math.Min(results.Length, slots.Count); index++)
        {
            if (results[index].Success)
            {
                evidence[slots[index]] = results[index].OperationEvidence;
            }
        }
    }

    private static int CountSuccessful(EditResult[]? results)
        => results is null ? 0 : results.Count(static r => r.Success);

    private static PartitionedEdits? PartitionEdits(ImmutableArray<ReplicaUploadEdit> edits)
    {
        var result = new PartitionedEdits();
        for (var slot = 0; slot < edits.Length; slot++)
        {
            var edit = edits[slot];
            switch (edit.Kind)
            {
                case FeatureEditOperationKind.Create when edit.Payload is GeoServicesFeature add:
                    result.Adds.Add(add);
                    result.AddSlots.Add(slot);
                    break;
                case FeatureEditOperationKind.Update when edit.Payload is GeoServicesFeature update:
                    result.Updates.Add(update);
                    result.UpdateSlots.Add(slot);
                    break;
                case FeatureEditOperationKind.Delete when edit.ObjectId is { } objectId:
                    result.Deletes.Add(objectId);
                    result.DeleteSlots.Add(slot);
                    break;
                default:
                    return null;
            }
        }

        return result;
    }

    private sealed class PartitionedEdits
    {
        public List<GeoServicesFeature> Adds { get; } = [];
        public List<GeoServicesFeature> Updates { get; } = [];
        public List<object> Deletes { get; } = [];
        public List<int> AddSlots { get; } = [];
        public List<int> UpdateSlots { get; } = [];
        public List<int> DeleteSlots { get; } = [];
    }

    private async Task<ReplicaLayerApplyResult> ExecuteTrackedAsync(
        int publicLayerId, Func<Task<ReplicaLayerApplyResult>> apply, CancellationToken cancellationToken)
    {
        _trackingLayer = true;
        try
        {
            return await ReceiptTracker!.ExecuteAsync(publicLayerId, apply, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _trackingLayer = false;
        }
    }

    private static bool HasFailure(EditResult[]? results)
        => results is not null && Array.Exists(results, static r => !r.Success);
}

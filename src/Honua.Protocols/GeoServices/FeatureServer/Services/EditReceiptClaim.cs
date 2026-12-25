// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// The answer of a keyed request is committed in the transaction of its edits. Recorded separately, a
// lost acknowledgement or a restart in between would let a retry apply the edits again.
// A writer that cannot do this keeps the key reserved for the whole dedupe window instead.
internal sealed class EditReceiptClaim(IdempotencyPayloadStore payloads, IdempotencyReservation reservation)
{
    public required string RequestFingerprint { get; init; }

    public required Action<Exception> OnStoreUnavailable { get; init; }

    // Another request committed an answer for this key first, so these edits were not kept.
    public bool Superseded { get; private set; }

    [RequiresPublishedLayerScope]
    public async Task<FeatureEditResult> ApplyAsync(
        IFeatureWriter writer,
        KeyedEdit edit,
        CancellationToken cancellationToken)
    {
        if (!writer.SupportsDurableReceipts)
        {
            return await HoldAsync(cancellationToken).ConfigureAwait(false)
                ? await writer.ApplyEditsAsync(edit.LayerId, edit.Batch, cancellationToken).ConfigureAwait(false)
                : FeatureEditResult.Rollback();
        }

        var application = await writer.ApplyEditsAsync(
            edit.LayerId,
            edit.Batch,
            new FeatureEditIdempotencyReceipt
            {
                Scope = IdempotencyPayloadStore.EditReceiptScope(reservation.ScopeKey),
                ExpiresAt = DateTimeOffset.UtcNow + IdempotencyPayloadStore.DedupeWindow,
                Payload = edit.Answer,
                OnlyWhenRowsCommitted = true
            },
            cancellationToken).ConfigureAwait(false);
        Superseded = application.SupersededByExistingReceipt;
        return application.Result;
    }

    public async Task<FeatureWriterTransactionCommitOutcome> CommitAsync(
        IFeatureWriterTransaction transaction,
        ReadOnlyMemory<byte> answer,
        CancellationToken cancellationToken)
    {
        if (!transaction.SupportsDurableReceipts)
        {
            return await HoldAsync(cancellationToken).ConfigureAwait(false)
                ? await transaction.CommitAsync(cancellationToken).ConfigureAwait(false)
                : FeatureWriterTransactionCommitOutcome.SupersededByExistingReceipt;
        }

        return await transaction.CommitAsync(
            new FeatureWriterTransactionReceipt
            {
                Scope = IdempotencyPayloadStore.EditReceiptScope(reservation.ScopeKey),
                ExpiresAt = DateTimeOffset.UtcNow + IdempotencyPayloadStore.DedupeWindow,
                Payload = answer
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HoldAsync(CancellationToken cancellationToken)
    {
        var held = await payloads.HoldAsync(reservation, OnStoreUnavailable, cancellationToken).ConfigureAwait(false);
        Superseded = !held;
        return held;
    }
}

internal readonly record struct KeyedEdit(
    int LayerId,
    FeatureEditBatch Batch,
    Func<FeatureEditResult, ReadOnlyMemory<byte>> Answer);

internal sealed record EditReceipt(EditReceiptClaim Claim, Func<ApplyEditsResponse, ReadOnlyMemory<byte>> Encode)
{
    public static EditReceipt? ForApplyEdits(EditReceiptClaim? claim)
        => claim is null
            ? null
            : new EditReceipt(claim, response => DistributedApplyEditsIdempotencyStore.Encode(claim.RequestFingerprint, response));

    public static EditReceipt? ForAppend(EditReceiptClaim? claim, AppendPartition partition)
        => claim is null
            ? null
            : new EditReceipt(claim, response => DistributedApplyEditsIdempotencyStore.EncodeAppend(
                claim.RequestFingerprint, FeatureServerEndpoints.CreateAppendResponse(response, partition)));

    public static EditReceipt? ForCalculate(EditReceiptClaim? claim)
        => claim is null
            ? null
            : new EditReceipt(claim, response => DistributedApplyEditsIdempotencyStore.EncodeCalculate(
                claim.RequestFingerprint,
                new CalculateResponse
                {
                    Success = response.Success,
                    UpdatedFeatureCount = response.UpdateResults?.Count(static result => result.Success) ?? 0
                }));
}

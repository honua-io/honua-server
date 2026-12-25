// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;

namespace Honua.Core.Features.Edit.Receipts;

// Both at-most-once stores share this reservation mechanic: concurrent same-key requests race for
// one reservation, the loser gets no token, and a store failure is reported without failing the request.
// A payload that was committed together with its edit is found even when recording it here failed.
public sealed class IdempotencyPayloadStore(
    IIdempotencyReservationStore reservations,
    IFeatureEditIdempotencyReceipts? editReceipts = null)
{
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromHours(24);

    public static readonly TimeSpan ReservationWindow = TimeSpan.FromSeconds(60);

    public static string EditReceiptScope(string key)
        => "rest-edit:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    // A lookup failure lets the retry proceed; an edit that is recorded with its key is still refused at commit.
    public async Task<byte[]?> TryGetAsync(string key, Action<Exception> onStoreUnavailable, CancellationToken cancellationToken)
        => await FindAsync(() => reservations.FindReceiptAsync(key, cancellationToken), onStoreUnavailable).ConfigureAwait(false)
            ?? await FindAsync(() => FindEditReceiptAsync(key, cancellationToken), onStoreUnavailable).ConfigureAwait(false);

    private async Task<byte[]?> FindEditReceiptAsync(string key, CancellationToken cancellationToken)
    {
        if (editReceipts is null)
        {
            return null;
        }

        var receipt = await editReceipts.TryReadAsync(EditReceiptScope(key), cancellationToken).ConfigureAwait(false);
        return receipt?.ToArray();
    }

    private static async Task<byte[]?> FindAsync(Func<Task<byte[]?>> find, Action<Exception> onStoreUnavailable)
    {
        try
        {
            return await find().ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            onStoreUnavailable(storeFailure);
            return null;
        }
    }

    // A store failure lets the request proceed, so an outage costs at most a duplicate. The token
    // is still returned so the caller's release path is uniform; releasing it is a no-op.
    public async Task<string?> TryReserveAsync(
        IdempotencyReservationRequest request,
        Action<Exception> onStoreUnavailable,
        CancellationToken cancellationToken)
    {
        try
        {
            var reservation = await reservations.TryReserveAsync(request.Key, request.Window, cancellationToken).ConfigureAwait(false);
            return reservation?.ReservationToken;
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            onStoreUnavailable(storeFailure);
            return Guid.NewGuid().ToString("N");
        }
    }

    // The receipt is written only when the key is free or still holds this request's reservation, so
    // an expired owner cannot overwrite a newer reservation or receipt.
    public async Task<bool> SetIfAbsentOrOwnedAsync(
        IdempotencyReceiptWrite write,
        Action<Exception> onStoreUnavailable,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(write.Reservation.ReservationToken);
        try
        {
            return await reservations.CompleteAsync(write, DedupeWindow, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            onStoreUnavailable(storeFailure);
            return false;
        }
    }

    // Keeps the key for the whole dedupe window before a write whose answer cannot be committed with it.
    // False when another request holds the key.
    public async Task<bool> HoldAsync(
        IdempotencyReservation reservation,
        Action<Exception> onStoreUnavailable,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reservations.ExtendAsync(reservation, DedupeWindow, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            onStoreUnavailable(storeFailure);
            throw new ServiceUnavailableException("The idempotency key could not be reserved, so nothing was written.", storeFailure);
        }
    }

    // Release takes no cancellation token, so a cancelled owner can still free its key, and removes
    // only this request's pending reservation.
    public async Task ReleaseAsync(IdempotencyReservation reservation, Action<Exception> onStoreUnavailable)
    {
        ArgumentException.ThrowIfNullOrEmpty(reservation.ReservationToken);
        try
        {
            await reservations.ReleaseAsync(reservation, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException)
        {
            onStoreUnavailable(storeFailure);
        }
    }
}

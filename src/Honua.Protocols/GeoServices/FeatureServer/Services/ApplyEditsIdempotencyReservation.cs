// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed record ApplyEditsIdempotencyTarget(
    string ServiceId,
    int LayerId,
    string IdempotencyKey);

internal readonly record struct ApplyEditsIdempotencyScopeResult(
    ApplyEditsIdempotencyScope? Scope,
    IResult? Error);

internal sealed class ApplyEditsIdempotencyLease(
    IApplyEditsIdempotencyStore store,
    ApplyEditsIdempotencyScope scope,
    string token)
{
    public IApplyEditsIdempotencyStore Store { get; } = store;

    public ApplyEditsIdempotencyScope Scope { get; } = scope;

    public string Token { get; } = token;

    public Task ReleaseAsync()
        => Store.ReleaseAsync(Scope, Token);
}

internal readonly record struct ApplyEditsIdempotencyAcquisition(
    ApplyEditsIdempotencyLease? Lease,
    IResult? EndedResult)
{
    public static ApplyEditsIdempotencyAcquisition Acquired(ApplyEditsIdempotencyLease lease)
        => new(lease, null);

    public static ApplyEditsIdempotencyAcquisition Ended(IResult result)
        => new(null, result);
}

internal sealed class ApplyEditsIdempotencyAttempt<TReceipt>
    where TReceipt : class
{
    public required HttpContext Context { get; init; }

    public required IApplyEditsIdempotencyStore Store { get; init; }

    public required ApplyEditsIdempotencyScope Scope { get; init; }

    public required Func<IApplyEditsIdempotencyStore, ApplyEditsIdempotencyScope, CancellationToken, Task<TReceipt?>> LoadReceiptAsync { get; init; }

    public required Func<TReceipt, ApplyEditsIdempotencyScope, bool> MatchesScope { get; init; }

    public required Func<TReceipt, IResult> ReplayResult { get; init; }

    public Action? OnKeyReused { get; init; }

    public Action? OnConflict { get; init; }
}

internal static class ApplyEditsIdempotencyReservation
{
    public static ApplyEditsIdempotencyScopeResult ResolveScope(
        HttpContext context,
        ApplyEditsIdempotencyTarget target,
        Func<string> computeFingerprint)
    {
        if (IdempotencyCaller.Resolve(context) is not { } caller)
        {
            return new ApplyEditsIdempotencyScopeResult(
                null,
                StandardErrorHelpers.CreateBadRequest(context, IdempotencyCaller.UnbindableCallerMessage));
        }

        return new ApplyEditsIdempotencyScopeResult(
            new ApplyEditsIdempotencyScope(
                target.ServiceId,
                target.LayerId,
                caller,
                new ApplyEditsRequestIdentity(target.IdempotencyKey, computeFingerprint())),
            null);
    }

    public static async Task<ApplyEditsIdempotencyAcquisition> AcquireAsync<TReceipt>(
        ApplyEditsIdempotencyAttempt<TReceipt> attempt,
        CancellationToken cancellationToken)
        where TReceipt : class
    {
        var store = attempt.Store;
        var replay = await attempt.LoadReceiptAsync(store, attempt.Scope, cancellationToken).ConfigureAwait(false);
        if (replay is not null && !attempt.MatchesScope(replay, attempt.Scope))
        {
            attempt.OnKeyReused?.Invoke();
            return ApplyEditsIdempotencyAcquisition.Ended(
                StandardErrorHelpers.CreateConflict(attempt.Context, ApplyEditsIdempotency.ReusedKeyConflictMessage));
        }

        if (replay is not null)
        {
            return ApplyEditsIdempotencyAcquisition.Ended(attempt.ReplayResult(replay));
        }

        var token = await store.TryReserveAsync(attempt.Scope, cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            attempt.OnConflict?.Invoke();
            return ApplyEditsIdempotencyAcquisition.Ended(
                StandardErrorHelpers.CreateConflict(attempt.Context, ApplyEditsIdempotency.ConcurrentRequestConflictMessage));
        }

        return ApplyEditsIdempotencyAcquisition.Acquired(
            new ApplyEditsIdempotencyLease(store, attempt.Scope, token));
    }
}

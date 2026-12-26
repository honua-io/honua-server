// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit.Receipts;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// What a retry meets after the server stopped between a commit and the recording of its answer: the
// reservation has lapsed and nothing was recorded.
internal sealed class ForgetfulReservationStore : IIdempotencyReservationStore
{
    public bool RecordsAnswers { get; set; }

    public Task<IdempotencyReservation?> TryReserveAsync(string scopeKey, TimeSpan reservationWindow, CancellationToken cancellationToken)
        => Task.FromResult<IdempotencyReservation?>(new IdempotencyReservation(scopeKey, Guid.NewGuid().ToString("n")));

    public Task<byte[]?> FindReceiptAsync(string scopeKey, CancellationToken cancellationToken)
        => Task.FromResult<byte[]?>(null);

    public Task<bool> CompleteAsync(IdempotencyReceiptWrite write, TimeSpan receiptRetention, CancellationToken cancellationToken)
        => Task.FromResult(RecordsAnswers);

    public Task<bool> ExtendAsync(IdempotencyReservation reservation, TimeSpan reservationWindow, CancellationToken cancellationToken)
        => Task.FromResult(true);

    public Task ReleaseAsync(IdempotencyReservation reservation, CancellationToken cancellationToken) => Task.CompletedTask;
}

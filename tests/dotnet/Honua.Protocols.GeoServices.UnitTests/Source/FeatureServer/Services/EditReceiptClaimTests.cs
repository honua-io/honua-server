// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.ApplyEdits)]
public sealed class EditReceiptClaimTests
{
    private const string Key = "layer-key";

    private readonly SteppedClock _time = new();
    private readonly InMemoryIdempotencyReservationStore _reservations;
    private readonly IFeatureWriter _writer = Substitute.For<IFeatureWriter>();
    private readonly KeyedEdit _edit = new(1, FeatureEditBatch.Create(deletes: [7]), _ => new byte[] { 1 });

    public EditReceiptClaimTests() => _reservations = new InMemoryIdempotencyReservationStore(_time);

    [UnitTest]
    public async Task ApplyAsync_WriterWithoutDurableReceipts_KeepsTheKeyForTheWholeDedupeWindow()
    {
        await ClaimOver(await ReserveAsync()).ApplyAsync(_writer, _edit, CancellationToken.None);

        _time.Advance(IdempotencyPayloadStore.DedupeWindow - TimeSpan.FromMinutes(1));
        (await _reservations.TryReserveAsync(Key, TimeSpan.FromMinutes(1), CancellationToken.None)).Should().BeNull();
        await _writer.Received(1).ApplyEditsAsync(1, _edit.Batch, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ApplyAsync_KeyTakenOverByAnotherRequest_WritesNothing()
    {
        var lapsed = ClaimOver(await ReserveAsync());
        _time.Advance(TimeSpan.FromMinutes(2));
        await ReserveAsync();

        await lapsed.ApplyAsync(_writer, _edit, CancellationToken.None);

        lapsed.Superseded.Should().BeTrue();
        await _writer.DidNotReceiveWithAnyArgs().ApplyEditsAsync(default, default!, default);
    }

    private async Task<IdempotencyReservation> ReserveAsync()
        => (await _reservations.TryReserveAsync(Key, TimeSpan.FromMinutes(1), CancellationToken.None))!.Value;

    private EditReceiptClaim ClaimOver(IdempotencyReservation reservation)
        => new(new IdempotencyPayloadStore(_reservations), reservation)
        {
            RequestFingerprint = "fingerprint",
            OnStoreUnavailable = failure => throw failure
        };

    private sealed class SteppedClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan step) => _now += step;
    }
}

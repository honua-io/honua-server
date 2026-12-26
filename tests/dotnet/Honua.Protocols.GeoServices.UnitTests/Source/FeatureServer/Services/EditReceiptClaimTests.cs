// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.ApplyEdits)]
public sealed class EditReceiptClaimTests
{
    private const string Key = "layer-key";

    private readonly SteppedClock _time = new();
    private readonly InMemoryIdempotencyReservationStore _reservations;
    private readonly IFeatureWriter _writer = Substitute.For<IFeatureWriter>();
    private readonly IFeatureWriterTransaction _transaction = Substitute.For<IFeatureWriterTransaction>();
    private readonly KeyedEdit _edit = new(1, FeatureEditBatch.Create(deletes: [7]), _ => new byte[] { 1 });

    public EditReceiptClaimTests() => _reservations = new InMemoryIdempotencyReservationStore(_time);

    [UnitTest]
    public async Task ApplyAsync_CommitOutcomeUnknown_KeepsTheKeyForTheWholeDedupeWindow()
    {
        StageOneDelete(FeatureWriterTransactionCommitOutcome.Unknown);

        var result = await ClaimOver(await ReserveAsync()).ApplyAsync(_writer, _edit, CancellationToken.None);

        result.DeleteResults.Should().ContainSingle(row => row.IsCommitOutcomeUnknown);
        _time.Advance(IdempotencyPayloadStore.DedupeWindow - TimeSpan.FromMinutes(1));
        (await TryReserveAsync()).Should().BeNull();
    }

    [UnitTest]
    public async Task ApplyAsync_FailureBeforeTheCommit_FreesTheKeyForARetryThatIsApplied()
    {
        StageOneDelete(FeatureWriterTransactionCommitOutcome.Committed);
        _writer.BeginTransactionAsync(default, default).ReturnsForAnyArgs(
            _ => throw new InvalidOperationException("The database is unreachable."),
            _ => _transaction);

        var first = await ReserveAsync();
        await FluentActions.Awaiting(() => ClaimOver(first).ApplyAsync(_writer, _edit, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        var retried = await ClaimOver(await ReserveAsync()).ApplyAsync(_writer, _edit, CancellationToken.None);

        retried.DeletedCount.Should().Be(1);
        await _transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ApplyAsync_KeyCannotBeHeld_CommitsNothing()
    {
        StageOneDelete(FeatureWriterTransactionCommitOutcome.Committed);
        var unavailable = Substitute.For<IIdempotencyReservationStore>();
        unavailable.ExtendAsync(default, default, default).ThrowsAsyncForAnyArgs(new TimeoutException());

        await FluentActions.Awaiting(() => ClaimOver(new IdempotencyReservation(Key, "token"), unavailable)
                .ApplyAsync(_writer, _edit, CancellationToken.None))
            .Should().ThrowAsync<ServiceUnavailableException>();

        await _transaction.DidNotReceiveWithAnyArgs().CommitAsync(default(CancellationToken));
    }

    [UnitTest]
    public async Task ApplyAsync_KeyTakenOverByAnotherRequest_CommitsNothing()
    {
        StageOneDelete(FeatureWriterTransactionCommitOutcome.Committed);
        var lapsed = ClaimOver(await ReserveAsync());
        _time.Advance(TimeSpan.FromMinutes(2));
        await ReserveAsync();

        await lapsed.ApplyAsync(_writer, _edit, CancellationToken.None);

        lapsed.Superseded.Should().BeTrue();
        await _transaction.DidNotReceiveWithAnyArgs().CommitAsync(default(CancellationToken));
    }

    private void StageOneDelete(FeatureWriterTransactionCommitOutcome outcome)
    {
        _writer.BeginTransactionAsync(default, default).ReturnsForAnyArgs(_transaction);
        _transaction.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(
            FeatureEditResult.Success(0, 0, 1, deleteResults: [EditOperationResult.Success(7)]));
        _transaction.CommitAsync(default(CancellationToken)).ReturnsForAnyArgs(outcome);
    }

    private Task<IdempotencyReservation?> TryReserveAsync()
        => _reservations.TryReserveAsync(Key, TimeSpan.FromMinutes(1), CancellationToken.None);

    private async Task<IdempotencyReservation> ReserveAsync() => (await TryReserveAsync())!.Value;

    private EditReceiptClaim ClaimOver(IdempotencyReservation reservation, IIdempotencyReservationStore? reservations = null)
        => new(new IdempotencyPayloadStore(reservations ?? _reservations), reservation)
        {
            RequestFingerprint = "fingerprint",
            OnStoreUnavailable = _ => { }
        };

    private sealed class SteppedClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan step) => _now += step;
    }
}

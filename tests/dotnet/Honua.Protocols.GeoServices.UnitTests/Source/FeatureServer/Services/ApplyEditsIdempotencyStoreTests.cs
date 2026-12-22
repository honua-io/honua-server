// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit.Receipts;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

// Merged idempotency store tests covering reservation concurrency, ownership, expiry, release,
// fingerprinting, header parsing, and serialization through IIdempotencyReservationStore.
[Protocol(TestProtocols.FeatureServer)]
public sealed class ApplyEditsIdempotencyStoreTests
{
    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryReserveAsync_ConcurrentSameScope_ExactlyOneWins()
    {
        var store = CreateStore();
        var scope = Scope(key: "key-race");

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => store.TryReserveAsync(scope)));

        results.Count(token => token is not null).Should().Be(1,
            "exactly one concurrent caller must win the reservation");
        results.Count(token => token is null).Should().Be(9,
            "all other concurrent callers must fail the reservation and return 409");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_BeforeSet_ReturnsNull()
    {
        var store = CreateStore();

        (await store.TryGetAsync(Scope())).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_AfterReservation_ReturnsPendingNull()
    {
        var store = CreateStore();
        var scope = Scope(key: "key-sentinel");

        (await store.TryReserveAsync(scope)).Should().NotBeNull("first reserve must succeed");

        (await store.TryGetAsync(scope)).Should().BeNull(
            "TryGetAsync must return null for a pending reservation until SetAsync stores the receipt");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_AfterSetAsync_ReturnsStoredResponse()
    {
        var store = CreateStore();
        var scope = Scope(key: "key-full");

        var reserved = await store.TryReserveAsync(scope);
        reserved.Should().NotBeNull();

        (await store.SetAsync(scope, reserved!, SampleResponse(objectId: 1))).Should().BeTrue();

        var replayed = await store.TryGetAsync(scope);
        replayed.Should().NotBeNull("SetAsync must replace the pending sentinel with the actual response");
        replayed!.Response.Success.Should().BeTrue();
        replayed.Response.AddResults.Should().ContainSingle();
        replayed.Response.AddResults![0].ObjectId.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task SetThenTryGet_WithBackingReservationStore_RoundTripsEncodedReceipt()
    {
        // Note: DistributedApplyEditsIdempotencyStore delegates persistence to IIdempotencyReservationStore
        // (backed by PostgresIdempotencyReservationStore in production), not IDistributedCache.
        var backing = new RecordingReservationStore();
        var store = new DistributedApplyEditsIdempotencyStore(
            backing,
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
        var scope = Scope(key: "key-backing-store");

        var token = await store.TryReserveAsync(scope);
        token.Should().NotBeNull();
        backing.TryReserveCalls.Should().Be(1);

        (await store.SetAsync(scope, token!, SampleResponse(objectId: 99))).Should().BeTrue();
        backing.CompleteCalls.Should().Be(1);

        var replay = await store.TryGetAsync(scope);
        backing.FindReceiptCalls.Should().Be(1);
        replay.Should().NotBeNull();
        replay!.Response.Success.Should().BeTrue();
        replay.Response.AddResults.Should().ContainSingle();
        replay.Response.AddResults![0].ObjectId.Should().Be(99);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task SetThenTryGet_WithInMemoryReservationStore_ReplaysOriginalObjectId()
    {
        var store = CreateStore();

        (await store.SetAsync(Scope(key: "key-in-memory"), "unreserved", SampleResponse(objectId: 7))).Should().BeTrue();

        var replay = await store.TryGetAsync(Scope(key: "key-in-memory"));
        replay.Should().NotBeNull();
        replay!.Response.AddResults![0].ObjectId.Should().Be(7);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task SetAsync_ForeignToken_DoesNotOverwriteTheOwner()
    {
        var store = CreateStore();
        var scope = Scope(key: "key-owned");
        var owner = await store.TryReserveAsync(scope);
        owner.Should().NotBeNull();

        (await store.SetAsync(scope, "not-the-owner", SampleResponse(objectId: 1))).Should().BeFalse();
        (await store.TryGetAsync(scope)).Should().BeNull();
        (await store.TryReserveAsync(scope)).Should().BeNull();

        (await store.SetAsync(scope, owner!, SampleResponse(objectId: 1))).Should().BeTrue();
        (await store.TryGetAsync(scope)).Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task SetAsync_AfterOwnReservationExpiredAndWasRetaken_DoesNotOverwriteTheNewOwner()
    {
        var time = new ManualTimeProvider();
        var store = CreateStore(time);
        var scope = Scope(key: "key-slow");
        var slow = await store.TryReserveAsync(scope);
        slow.Should().NotBeNull();

        time.Advance(IdempotencyPayloadStore.ReservationWindow + TimeSpan.FromSeconds(1));
        var retry = await store.TryReserveAsync(scope);
        retry.Should().NotBeNull();

        (await store.SetAsync(scope, slow!, SampleResponse(objectId: 1))).Should().BeFalse();
        (await store.TryGetAsync(scope)).Should().BeNull();
        (await store.SetAsync(scope, retry!, SampleResponse(objectId: 1))).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryReserveAsync_WindowSizedToRequestTimeout_HoldsForTheWholeRequest()
    {
        DistributedApplyEditsIdempotencyStore.ReservationWindowFor(TimeSpan.FromSeconds(10))
            .Should().Be(IdempotencyPayloadStore.ReservationWindow);
        var window = DistributedApplyEditsIdempotencyStore.ReservationWindowFor(TimeSpan.FromMinutes(10));
        window.Should().Be(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(30));

        var time = new ManualTimeProvider();
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(time),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance,
            reservationWindow: window);
        var scope = Scope(key: "key-long");
        (await store.TryReserveAsync(scope)).Should().NotBeNull();

        time.Advance(TimeSpan.FromMinutes(10));
        (await store.TryReserveAsync(scope)).Should().BeNull();

        time.Advance(window - TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        (await store.TryReserveAsync(scope)).Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_SameKeyForADifferentRequest_ReportsTheMismatch()
    {
        var store = CreateStore();
        var recorded = Scope() with { Request = new ApplyEditsRequestIdentity("key-1", ApplyEditsRequestFingerprint.Of(AddRequest("a"))) };
        var reused = Scope() with { Request = new ApplyEditsRequestIdentity("key-1", ApplyEditsRequestFingerprint.Of(AddRequest("b"))) };

        (await store.SetAsync(recorded, "unreserved", SampleResponse())).Should().BeTrue();

        var receipt = await store.TryGetAsync(reused);
        receipt.Should().NotBeNull();
        receipt!.IsFor(recorded).Should().BeTrue();
        receipt.IsFor(reused).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_DifferentPrincipal_DoesNotReplay()
    {
        var store = CreateStore();

        (await store.SetAsync(Scope(principal: "alice"), "unreserved", SampleResponse())).Should().BeTrue();

        (await store.TryGetAsync(Scope(principal: "mallory"))).Should().BeNull(
            "an idempotency key must not replay another principal's response");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_DifferentLayer_DoesNotReplay()
    {
        var store = CreateStore();

        (await store.SetAsync(Scope(layer: 0), "unreserved", SampleResponse())).Should().BeTrue();

        (await store.TryGetAsync(Scope(layer: 1))).Should().BeNull(
            "the same key on a different layer is a distinct edit");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void RequestFingerprint_CoversTheEditsAndInSr()
    {
        var baseline = ApplyEditsRequestFingerprint.Of(AddRequest("a"));

        ApplyEditsRequestFingerprint.Of(AddRequest("a")).Should().Be(baseline);
        ApplyEditsRequestFingerprint.Of(AddRequest("b")).Should().NotBe(baseline);
        var reprojected = AddRequest("a");
        reprojected.InSr = "3857";
        ApplyEditsRequestFingerprint.Of(reprojected).Should().NotBe(baseline);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void RequestFingerprint_KeepsTheJsonTypeOfAttributeValues()
    {
        static ApplyEditsRequest WithCode(string json)
            => new()
            {
                Adds = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["code"] = JsonElement.Parse(json) } }]
            };

        ApplyEditsRequestFingerprint.Of(WithCode("7")).Should().NotBe(ApplyEditsRequestFingerprint.Of(WithCode("\"7\"")));
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void RequestFingerprint_TreatsAnObjectIdAsOneDeleteWhateverItsEncoding()
    {
        var asNumber = ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest { Deletes = [42L] });

        ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest { Deletes = ["42"] }).Should().Be(asNumber);
        ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest { Deletes = [double.PositiveInfinity] }).Should().NotBe(asNumber);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void ServiceRequestFingerprint_ChangesWhenALayerIsAdded()
    {
        var options = new ApplyEditsRequest();
        var layerA = new ServiceLayerEdits { Id = 0, Adds = AddRequest("a").Adds };
        var layerC = new ServiceLayerEdits { Id = 2, Adds = AddRequest("c").Adds };

        ApplyEditsRequestFingerprint.Of(options, [layerA])
            .Should().NotBe(ApplyEditsRequestFingerprint.Of(options, [layerA, layerC]));
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void ParameterFingerprint_IgnoresARefreshedToken()
    {
        static Dictionary<string, StringValues> Calculate(string token, string where)
            => new() { ["where"] = where, ["calcExpression"] = "[]", ["token"] = token };

        var first = ApplyEditsRequestFingerprint.Of("calculate", Calculate("t1", "a = 1"));

        ApplyEditsRequestFingerprint.Of("calculate", Calculate("t2", "a = 1")).Should().Be(first);
        ApplyEditsRequestFingerprint.Of("calculate", Calculate("t1", "a = 2")).Should().NotBe(first);
        ApplyEditsRequestFingerprint.Of("append", Calculate("t1", "a = 1")).Should().NotBe(first);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ReleaseAsync_AfterReservation_AllowsTheSameKeyToReserveAgain()
    {
        var store = CreateStore();
        var scope = Scope(key: "release-then-retry");

        var token = await store.TryReserveAsync(scope);
        token.Should().NotBeNull();
        (await store.TryReserveAsync(scope)).Should().BeNull("the reservation is still held");

        await store.ReleaseAsync(scope, token!);

        (await store.TryReserveAsync(scope)).Should().NotBeNull(
            "a released reservation must not pin the key for the rest of the reservation window");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ReleaseAsync_WithInProcessFallback_AllowsTheSameKeyToReserveAgain()
    {
        var store = CreateStore();
        var scope = Scope(key: "release-then-retry-fallback");

        var token = await store.TryReserveAsync(scope);
        token.Should().NotBeNull();
        await store.ReleaseAsync(scope, token!);

        var nextToken = await store.TryReserveAsync(scope);
        nextToken.Should().NotBeNullOrWhiteSpace();
        (await store.TryReserveAsync(scope)).Should().BeNull("a new reservation must hold the scope against duplicates");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ReleaseAsync_AfterRecordedResponse_LeavesTheReplayValueIntact()
    {
        var store = CreateStore();
        var scope = Scope(key: "recorded-then-released");

        var token = await store.TryReserveAsync(scope);
        token.Should().NotBeNull();
        (await store.SetAsync(scope, token!, SampleResponse(objectId: 1234))).Should().BeTrue();

        await store.ReleaseAsync(scope, token!);

        var replay = await store.TryGetAsync(scope);
        replay.Should().NotBeNull("a recorded response must survive a release");
        replay!.Response.AddResults![0].ObjectId.Should().Be(1234);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ReleaseAsync_WithoutReservation_IsANoOp()
    {
        var store = CreateStore();
        var scope = Scope(key: "never-reserved");

        await store.ReleaseAsync(scope, "a-token-that-never-reserved-anything");

        var token = await store.TryReserveAsync(scope);
        token.Should().NotBeNullOrWhiteSpace();
        (await store.TryReserveAsync(scope)).Should().BeNull("a new reservation must hold the scope against duplicates");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ReleaseAsync_WithLapsedOwnersToken_LeavesTheSuccessorsReservationHeld()
    {
        var store = CreateStore();
        var scope = Scope(key: "lapsed-owner");

        var lapsedToken = await store.TryReserveAsync(scope);
        lapsedToken.Should().NotBeNull();

        await store.ReleaseAsync(scope, lapsedToken!);
        var successorToken = await store.TryReserveAsync(scope);
        successorToken.Should().NotBeNull();
        successorToken.Should().NotBe(lapsedToken, "each reservation must be uniquely identifiable");

        await store.ReleaseAsync(scope, lapsedToken!);

        (await store.TryReserveAsync(scope)).Should().BeNull(
            "the successor still owns the key, so a late release from the lapsed owner must not free it");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_NoHeader_ReturnsNullKeyWithoutError()
    {
        var context = new DefaultHttpContext();

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out var key, out var error);

        ok.Should().BeTrue();
        key.Should().BeNull();
        error.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_ValidHeader_ReturnsTrimmedKey()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] = "  abc-123  ";

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out var key, out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        key.Should().Be("abc-123");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_EmptyHeader_ReturnsError()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] = "   ";

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out var key, out var error);

        ok.Should().BeFalse();
        key.Should().BeNull();
        error.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_TooLongHeader_ReturnsError()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] =
            new string('x', ApplyEditsIdempotency.MaxKeyLength + 1);

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_ControlCharacter_ReturnsError()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] = "abc\u0001def";

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    private static DistributedApplyEditsIdempotencyStore CreateStore(TimeProvider? time = null)
        => new(
            new InMemoryIdempotencyReservationStore(time),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

    private static ApplyEditsIdempotencyScope Scope(
        string key = "key-1",
        int layer = 0,
        string principal = "alice")
        => new("svc", layer, new IdempotencyCaller("none", principal), new ApplyEditsRequestIdentity(key, ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));

    private static ApplyEditsRequest AddRequest(string name)
        => new()
        {
            Adds = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["name"] = name } }]
        };

    private static ApplyEditsResponse SampleResponse(long objectId = 42)
        => new()
        {
            Success = true,
            AddResults = [new EditResult { ObjectId = objectId, Success = true }],
            UpdateResults = [],
            DeleteResults = []
        };

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 12, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RecordingReservationStore : IIdempotencyReservationStore
    {
        private readonly InMemoryIdempotencyReservationStore _inner = new();

        public int FindReceiptCalls { get; private set; }
        public int TryReserveCalls { get; private set; }
        public int CompleteCalls { get; private set; }

        public Task<byte[]?> FindReceiptAsync(string scopeKey, CancellationToken cancellationToken)
        {
            FindReceiptCalls++;
            return _inner.FindReceiptAsync(scopeKey, cancellationToken);
        }

        public Task<IdempotencyReservation?> TryReserveAsync(string scopeKey, TimeSpan reservationWindow, CancellationToken cancellationToken)
        {
            TryReserveCalls++;
            return _inner.TryReserveAsync(scopeKey, reservationWindow, cancellationToken);
        }

        public Task<bool> CompleteAsync(IdempotencyReceiptWrite write, TimeSpan receiptRetention, CancellationToken cancellationToken)
        {
            CompleteCalls++;
            return _inner.CompleteAsync(write, receiptRetention, cancellationToken);
        }

        public Task ReleaseAsync(IdempotencyReservation reservation, CancellationToken cancellationToken)
            => _inner.ReleaseAsync(reservation, cancellationToken);
    }
}

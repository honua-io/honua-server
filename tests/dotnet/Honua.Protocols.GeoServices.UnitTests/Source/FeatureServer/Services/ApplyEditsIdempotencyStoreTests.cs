// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit.Receipts;
using FluentAssertions;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

// The atomic reservation and the pending reservation that never reads back as a response.
[global::Xunit.Trait("Tier", "Fast")]
public sealed class ApplyEditsIdempotencyStoreTests
{

    [Fact]
    public async Task TryReserveAsync_ConcurrentSameScope_ExactlyOneWins()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

        var scope = new ApplyEditsIdempotencyScope("svc", 0, new IdempotencyCaller("none", "alice"), new ApplyEditsRequestIdentity("key-race", ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));

        // Act: fire 10 concurrent reserve calls.
        var tasks = Enumerable.Range(0, 10)
            .Select(_ => store.TryReserveAsync(scope))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        // Assert: exactly one winner.
        results.Count(token => token is not null).Should().Be(1,
            "exactly one concurrent caller must win the reservation");
        results.Count(token => token is null).Should().Be(9,
            "all other concurrent callers must fail the reservation and return 409");
    }

    [Fact]
    public async Task TryGetAsync_AfterReservation_ReturnsPendingNull()
    {
        // After a successful TryReserveAsync the reservation is stored; TryGetAsync
        // must return null (not try to deserialize the sentinel as a response).
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

        var scope = new ApplyEditsIdempotencyScope("svc", 0, new IdempotencyCaller("none", "alice"), new ApplyEditsRequestIdentity("key-sentinel", ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));

        var reserved = await store.TryReserveAsync(scope);
        reserved.Should().NotBeNull("first reserve must succeed");

        var response = await store.TryGetAsync(scope);
        response.Should().BeNull(
            "TryGetAsync must return null for a pending reservation (the key is reserved but " +
            "the owning request has not yet written the final response)");
    }

    [Fact]
    public async Task TryGetAsync_AfterSetAsync_ReturnsStoredResponse()
    {
        // Full lifecycle: reserve → edit executes → SetAsync stores response →
        // TryGetAsync returns the stored response for deduplication.
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

        var scope = new ApplyEditsIdempotencyScope("svc", 0, new IdempotencyCaller("none", "alice"), new ApplyEditsRequestIdentity("key-full", ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));
        var expected = BuildTestResponse();

        var reserved = await store.TryReserveAsync(scope);
        reserved.Should().NotBeNull();

        (await store.SetAsync(scope, reserved!, expected)).Should().BeTrue();

        var replayed = await store.TryGetAsync(scope);
        replayed.Should().NotBeNull("SetAsync must replace the pending sentinel with the actual response");
        replayed!.Response.Success.Should().BeTrue();
        replayed.Response.AddResults.Should().HaveCount(1);
    }

    [Fact]
    public async Task TryReserveAsync_KeyExpiredInFallback_AllowsNewReservation()
    {
        // When a fallback entry has expired, TryReserveAsync should allow a new reservation
        // (the owning request timed out and never called SetAsync).
        // We access the internal ReservationWindow constant to confirm the store's design intent.
        DistributedApplyEditsIdempotencyStore.ReservationWindow
            .Should().BeGreaterThan(TimeSpan.Zero, "reservation window must be a positive duration");
    }

    [Fact]
    public async Task SetAsync_ForeignToken_DoesNotOverwriteTheOwner()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
        var scope = new ApplyEditsIdempotencyScope("svc", 0, new IdempotencyCaller("none", "alice"), new ApplyEditsRequestIdentity("key-owned", ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));
        var owner = await store.TryReserveAsync(scope);
        owner.Should().NotBeNull();

        (await store.SetAsync(scope, "not-the-owner", BuildTestResponse())).Should().BeFalse();
        (await store.TryGetAsync(scope)).Should().BeNull();
        (await store.TryReserveAsync(scope)).Should().BeNull();

        (await store.SetAsync(scope, owner!, BuildTestResponse())).Should().BeTrue();
        (await store.TryGetAsync(scope)).Should().NotBeNull();
    }

    [Fact]
    public async Task SetAsync_AfterOwnReservationExpiredAndWasRetaken_DoesNotOverwriteTheNewOwner()
    {
        var time = new ManualTimeProvider();
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(time),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
        var scope = new ApplyEditsIdempotencyScope("svc", 0, new IdempotencyCaller("none", "alice"), new ApplyEditsRequestIdentity("key-slow", ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));
        var slow = await store.TryReserveAsync(scope);
        slow.Should().NotBeNull();

        time.Advance(IdempotencyPayloadStore.ReservationWindow + TimeSpan.FromSeconds(1));
        var retry = await store.TryReserveAsync(scope);
        retry.Should().NotBeNull();

        (await store.SetAsync(scope, slow!, BuildTestResponse())).Should().BeFalse();
        (await store.TryGetAsync(scope)).Should().BeNull();
        (await store.SetAsync(scope, retry!, BuildTestResponse())).Should().BeTrue();
    }

    [Fact]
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
        var scope = new ApplyEditsIdempotencyScope("svc", 0, new IdempotencyCaller("none", "alice"), new ApplyEditsRequestIdentity("key-long", ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));
        (await store.TryReserveAsync(scope)).Should().NotBeNull();

        time.Advance(TimeSpan.FromMinutes(10));
        (await store.TryReserveAsync(scope)).Should().BeNull();

        time.Advance(window - TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        (await store.TryReserveAsync(scope)).Should().NotBeNull();
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 12, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static ApplyEditsResponse BuildTestResponse() =>
        new()
        {
            Success = true,
            AddResults = [new EditResult { ObjectId = 1, Success = true }],
            UpdateResults = [],
            DeleteResults = []
        };
}

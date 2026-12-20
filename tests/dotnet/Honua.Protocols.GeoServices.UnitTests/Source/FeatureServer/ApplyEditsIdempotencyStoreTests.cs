// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
public sealed class ApplyEditsIdempotencyStoreTests
{
    private static ApplyEditsResponse SampleResponse(long objectId = 42)
        => new()
        {
            Success = true,
            AddResults = [new EditResult { ObjectId = objectId, Success = true }]
        };

    private static ApplyEditsIdempotencyScope Scope(
        string key = "key-1",
        string service = "svc",
        int layer = 0,
        string principal = "alice")
        => new(service, layer, new IdempotencyCaller("none", principal), new ApplyEditsRequestIdentity(key, ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_BeforeSet_ReturnsNull()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

        var result = await store.TryGetAsync(Scope());

        result.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task SetThenTryGet_WithDistributedCache_ReplaysOriginalObjectId()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

        (await store.SetAsync(Scope(), "unreserved", SampleResponse(objectId: 99))).Should().BeTrue();

        var replay = await store.TryGetAsync(Scope());

        replay.Should().NotBeNull();
        replay!.Response.Success.Should().BeTrue();
        replay.Response.AddResults.Should().ContainSingle();
        replay.Response.AddResults![0].ObjectId.Should().Be(99);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task SetThenTryGet_WithInProcessFallback_ReplaysOriginalObjectId()
    {
        // No IDistributedCache configured -> the in-process fallback dictionary is exercised.
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

        (await store.SetAsync(Scope(), "unreserved", SampleResponse(objectId: 7))).Should().BeTrue();

        var replay = await store.TryGetAsync(Scope());

        replay.Should().NotBeNull();
        replay!.Response.AddResults![0].ObjectId.Should().Be(7);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_SameKeyForADifferentRequest_ReportsTheMismatch()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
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
        static Dictionary<string, Microsoft.Extensions.Primitives.StringValues> Calculate(string token, string where)
            => new() { ["where"] = where, ["calcExpression"] = "[]", ["token"] = token };

        var first = ApplyEditsRequestFingerprint.Of("calculate", Calculate("t1", "a = 1"));

        ApplyEditsRequestFingerprint.Of("calculate", Calculate("t2", "a = 1")).Should().Be(first);
        ApplyEditsRequestFingerprint.Of("calculate", Calculate("t1", "a = 2")).Should().NotBe(first);
        ApplyEditsRequestFingerprint.Of("append", Calculate("t1", "a = 1")).Should().NotBe(first);
    }

    private static ApplyEditsRequest AddRequest(string name)
        => new()
        {
            Adds = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["name"] = name } }]
        };

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_DifferentPrincipal_DoesNotReplay()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

        (await store.SetAsync(Scope(principal: "alice"), "unreserved", SampleResponse())).Should().BeTrue();

        var replay = await store.TryGetAsync(Scope(principal: "mallory"));

        replay.Should().BeNull("an idempotency key must not replay another principal's response");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task TryGetAsync_DifferentLayer_DoesNotReplay()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

        (await store.SetAsync(Scope(layer: 0), "unreserved", SampleResponse())).Should().BeTrue();

        var replay = await store.TryGetAsync(Scope(layer: 1));

        replay.Should().BeNull("the same key on a different layer is a distinct edit");
    }

    // ─── Reservation release ──────────────────────────────────────────────

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ReleaseAsync_AfterReservation_AllowsTheSameKeyToReserveAgain()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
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
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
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
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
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
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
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
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
        var scope = Scope(key: "lapsed-owner");

        var lapsedToken = await store.TryReserveAsync(scope);
        lapsedToken.Should().NotBeNull();

        // The first owner's window lapses and a retry acquires the key for itself.
        await store.ReleaseAsync(scope, lapsedToken!);
        var successorToken = await store.TryReserveAsync(scope);
        successorToken.Should().NotBeNull();
        successorToken.Should().NotBe(lapsedToken, "each reservation must be uniquely identifiable");

        // The original request finally unwinds and releases the token it was handed.
        await store.ReleaseAsync(scope, lapsedToken!);

        (await store.TryReserveAsync(scope)).Should().BeNull(
            "the successor still owns the key, so a late release from the lapsed owner must not " +
            "free it and let a third request execute concurrently");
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
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] = "abcdef";

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }
}

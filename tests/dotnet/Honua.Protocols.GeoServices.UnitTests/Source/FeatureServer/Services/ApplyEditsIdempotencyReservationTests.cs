// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Edit.Receipts;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ApplyEditsIdempotencyReservationTests
{
    private static readonly string FingerprintA = new('a', 64);
    private static readonly string FingerprintB = new('b', 64);

    private static DefaultHttpContext CreateAuthenticatedContext(string subject = "alice")
        => new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], "TestAuth"))
        };

    private static DefaultHttpContext CreateUnbindableAuthenticatedContext()
        => new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "editor")], "TestAuth"))
        };

    private static DistributedApplyEditsIdempotencyStore CreateStore()
        => new(new InMemoryIdempotencyReservationStore(), NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

    private static ApplyEditsIdempotencyScope CreateScope(string key, string fingerprint)
        => new("svc", 0, new IdempotencyCaller("none", "alice"), new ApplyEditsRequestIdentity(key, fingerprint));

    private static ApplyEditsIdempotencyAttempt<ApplyEditsReceipt> CreateAttempt(
        HttpContext context,
        IApplyEditsIdempotencyStore store,
        ApplyEditsIdempotencyScope scope)
        => new()
        {
            Context = context,
            Store = store,
            Scope = scope,
            LoadReceiptAsync = (s, sc, ct) => s.TryGetAsync(sc, ct),
            MatchesScope = (r, sc) => r.IsFor(sc),
            ReplayResult = r => Results.Json(r.Response)
        };

    private static async Task<int> ExecuteStatusCodeAsync(IResult result)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        return context.Response.StatusCode;
    }

    [Fact]
    public async Task ResolveScope_UnbindableAuthenticatedCaller_ReturnsBadRequestWithoutComputingFingerprint()
    {
        var context = CreateUnbindableAuthenticatedContext();
        var target = new ApplyEditsIdempotencyTarget("svc", 0, "k1");
        var fingerprintComputed = false;

        var result = ApplyEditsIdempotencyReservation.ResolveScope(
            context,
            target,
            () =>
            {
                fingerprintComputed = true;
                return FingerprintA;
            });

        fingerprintComputed.Should().BeFalse();
        result.Scope.Should().BeNull();
        result.Error.Should().NotBeNull();
        (await ExecuteStatusCodeAsync(result.Error!)).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public void ResolveScope_AuthenticatedContext_ReturnsScopedRequest()
    {
        var context = CreateAuthenticatedContext("alice");
        var target = new ApplyEditsIdempotencyTarget("svc", 2, "k1");

        var result = ApplyEditsIdempotencyReservation.ResolveScope(context, target, () => FingerprintA);

        result.Error.Should().BeNull();
        result.Scope.Should().NotBeNull();
        result.Scope!.Value.ServiceId.Should().Be("svc");
        result.Scope.Value.LayerId.Should().Be(2);
        result.Scope.Value.Request.Should().Be(new ApplyEditsRequestIdentity("k1", FingerprintA));
    }

    [Fact]
    public async Task AcquireAsync_FreshKey_AcquiresLeaseAndReleases()
    {
        var store = CreateStore();
        var scope = CreateScope("fresh-key", FingerprintA);
        var acquisition = await ApplyEditsIdempotencyReservation.AcquireAsync(
            CreateAttempt(CreateAuthenticatedContext(), store, scope), CancellationToken.None);

        acquisition.EndedResult.Should().BeNull();
        acquisition.Lease.Should().NotBeNull();

        await acquisition.Lease!.ReleaseAsync();
        (await store.TryReserveAsync(scope)).Should().NotBeNull();
    }

    [Fact]
    public async Task AcquireAsync_ReusedKeyDifferentFingerprint_InvokesHookAndReturnsConflict()
    {
        var store = CreateStore();
        var first = CreateScope("reused-key", FingerprintA);
        var token = await store.TryReserveAsync(first);
        await store.SetAsync(first, token!, new ApplyEditsResponse { Success = true });

        var reusedHookCalled = false;
        var second = CreateScope("reused-key", FingerprintB);
        var attempt = new ApplyEditsIdempotencyAttempt<ApplyEditsReceipt>
        {
            Context = CreateAuthenticatedContext(),
            Store = store,
            Scope = second,
            LoadReceiptAsync = (s, sc, ct) => s.TryGetAsync(sc, ct),
            MatchesScope = (r, sc) => r.IsFor(sc),
            ReplayResult = r => Results.Json(r.Response),
            OnKeyReused = () => reusedHookCalled = true
        };

        var acquisition = await ApplyEditsIdempotencyReservation.AcquireAsync(attempt, CancellationToken.None);

        reusedHookCalled.Should().BeTrue();
        acquisition.Lease.Should().BeNull();
        (await ExecuteStatusCodeAsync(acquisition.EndedResult!)).Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task AcquireAsync_MatchingReceipt_ReplaysRecordedResponse()
    {
        var store = CreateStore();
        var scope = CreateScope("replay-key", FingerprintA);
        var token = await store.TryReserveAsync(scope);
        var recorded = new ApplyEditsResponse { Success = true, EditMoment = 12345 };
        await store.SetAsync(scope, token!, recorded);

        var acquisition = await ApplyEditsIdempotencyReservation.AcquireAsync(
            CreateAttempt(CreateAuthenticatedContext(), store, scope), CancellationToken.None);

        acquisition.Lease.Should().BeNull();
        acquisition.EndedResult.Should().BeOfType<JsonHttpResult<ApplyEditsResponse>>()
            .Which.Value!.EditMoment.Should().Be(12345);
    }

    [Fact]
    public async Task AcquireAsync_ActiveReservation_InvokesConflictHookAndReturnsConflict()
    {
        var store = CreateStore();
        var scope = CreateScope("busy-key", FingerprintA);
        (await store.TryReserveAsync(scope)).Should().NotBeNull();

        var conflictHookCalled = false;
        var attempt = new ApplyEditsIdempotencyAttempt<ApplyEditsReceipt>
        {
            Context = CreateAuthenticatedContext(),
            Store = store,
            Scope = scope,
            LoadReceiptAsync = (s, sc, ct) => s.TryGetAsync(sc, ct),
            MatchesScope = (r, sc) => r.IsFor(sc),
            ReplayResult = r => Results.Json(r.Response),
            OnConflict = () => conflictHookCalled = true
        };

        var acquisition = await ApplyEditsIdempotencyReservation.AcquireAsync(attempt, CancellationToken.None);

        conflictHookCalled.Should().BeTrue();
        acquisition.Lease.Should().BeNull();
        (await ExecuteStatusCodeAsync(acquisition.EndedResult!)).Should().Be(StatusCodes.Status409Conflict);
    }
}

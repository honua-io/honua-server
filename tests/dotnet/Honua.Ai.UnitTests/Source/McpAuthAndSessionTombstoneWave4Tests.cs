// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Security.Claims;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authentication;

namespace Honua.Ai.UnitTests.Source;

[Protocol(TestProtocols.Mcp)]
public sealed class McpAuthAndSessionTombstoneWave4Tests
{
    [UnitTest]
    public void CreateTrustedBearerPrincipal_PreservesFrameworkOwnedSubjectIssuerAndOwnerClaims()
    {
        const string upstreamIssuer = "https://idp.example.com";
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "alice"),
            new Claim("sub", "alice"),
            new Claim("iss", "https://honua.local"),
        ], OidcAuthenticationExtensions.OperatorBearerScheme);
        CanonicalSecurityActor.StampFrameworkClaim(identity, OwnerIdentityScope.SubjectIssuerClaim, upstreamIssuer);
        CanonicalSecurityActor.StampFrameworkClaim(identity, OwnerIdentityScope.OwnerClaim, "idp:alice");

        var ticket = new AuthenticationTicket(
            new ClaimsPrincipal(identity),
            OidcAuthenticationExtensions.OperatorBearerScheme);
        var result = AuthenticateResult.Success(ticket);

        var promoted = McpBearerAuthenticationEndpointExtensions.CreateTrustedBearerPrincipal(result);

        promoted.Should().NotBeNull();
        var subjectIssuerClaim = promoted!.FindFirst(OwnerIdentityScope.SubjectIssuerClaim);
        subjectIssuerClaim.Should().NotBeNull();
        subjectIssuerClaim!.Value.Should().Be(upstreamIssuer);
        CanonicalSecurityActor.IsFrameworkOwnedClaim(subjectIssuerClaim).Should().BeTrue();

        var ownerClaim = promoted.FindFirst(OwnerIdentityScope.OwnerClaim);
        ownerClaim.Should().NotBeNull();
        ownerClaim!.Value.Should().Be("idp:alice");
        CanonicalSecurityActor.IsFrameworkOwnedClaim(ownerClaim).Should().BeTrue();

        var resolved = CanonicalSecurityActor.Resolve(promoted);
        resolved.Should().NotBeNull();
        resolved!.ActorId.Should().Be($"operatorbearer:subject:{Uri.EscapeDataString(upstreamIssuer)}:alice");
        CanonicalSecurityActor.ResolveIdentityKey(resolved.ActorId)
            .Should().Be($"subject:{Uri.EscapeDataString(upstreamIssuer)}:alice");
    }

    [UnitTest]
    public void CreateTrustedBearerPrincipal_StripsUnstampedForgedSubjectIssuerAndOwnerClaims()
    {
        var forged = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "alice"),
            new Claim("sub", "alice"),
            new Claim("iss", "https://honua.local"),
            new Claim(OwnerIdentityScope.SubjectIssuerClaim, "https://evil.example"),
            new Claim(OwnerIdentityScope.OwnerClaim, "forged-owner"),
        ], OidcAuthenticationExtensions.OperatorBearerScheme));
        var result = AuthenticateResult.Success(
            new AuthenticationTicket(forged, OidcAuthenticationExtensions.OperatorBearerScheme));

        var promoted = McpBearerAuthenticationEndpointExtensions.CreateTrustedBearerPrincipal(result);

        promoted.Should().NotBeNull();
        promoted!.FindFirst(OwnerIdentityScope.SubjectIssuerClaim).Should().BeNull();
        promoted.FindFirst(OwnerIdentityScope.OwnerClaim).Should().BeNull();
        CanonicalSecurityActor.Resolve(promoted)!.ActorId.Should().Be("operatorbearer:subject:-:alice");
    }

    [UnitTest]
    public async Task TerminateAsync_ChurnBeyondMaxSessions_BoundsTombstonesAndExpiresPromptly()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var store = new InMemorySessionStore();
        await using var manager = new McpSessionManager(
            maxSessions: 8,
            idleTimeout: TimeSpan.FromMinutes(30),
            timeProvider: time,
            store: store,
            maxSessionsPerPrincipal: 4);

        string? lastTerminated = null;
        for (var i = 0; i < 40; i++)
        {
            var id = await manager.TryCreateSessionAsync("sub:churner", false, null, CancellationToken.None);
            id.Should().NotBeNull();
            var termination = await manager.TerminateAsync(id!, CancellationToken.None);
            termination.Should().Be(McpSessionTermination.Terminated);
            lastTerminated = id;
            manager.RemovedSessionCount.Should().BeLessThanOrEqualTo(8);
        }

        // Within the short race window, a stale shared-store record for the recently terminated session cannot be adopted.
        await store.SaveAsync(
            new McpSessionRecord(lastTerminated!, "sub:churner", false, null, time.GetUtcNow()),
            TimeSpan.FromMinutes(30),
            CancellationToken.None);
        (await manager.ValidateAccessAsync(lastTerminated!, "sub:churner", CancellationToken.None))
            .Should().Be(McpSessionValidation.Unknown);

        // Advancing past the short tombstone TTL (well before the 30-minute idleTimeout) evicts stale tombstones.
        time.Advance(TimeSpan.FromSeconds(31));
        var fresh = await manager.TryCreateSessionAsync("sub:churner", false, null, CancellationToken.None);
        fresh.Should().NotBeNull();
        (await manager.TerminateAsync(fresh!, CancellationToken.None)).Should().Be(McpSessionTermination.Terminated);
        manager.RemovedSessionCount.Should().Be(1);
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class InMemorySessionStore : IMcpSessionStore
    {
        private readonly ConcurrentDictionary<string, McpSessionRecord> _records = new(StringComparer.Ordinal);

        public Task SaveAsync(McpSessionRecord record, TimeSpan idleTimeout, CancellationToken cancellationToken)
        {
            _records[record.SessionId] = record;
            return Task.CompletedTask;
        }

        public Task<McpSessionRecord?> GetAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult(_records.TryGetValue(sessionId, out var record) ? record : null);

        public Task<bool> TouchAsync(string sessionId, TimeSpan idleTimeout, CancellationToken cancellationToken)
            => Task.FromResult(_records.ContainsKey(sessionId));

        public Task<bool> ExistsAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult(_records.ContainsKey(sessionId));

        public Task RemoveAsync(string sessionId, CancellationToken cancellationToken)
        {
            _records.TryRemove(sessionId, out _);
            return Task.CompletedTask;
        }

        public Task<bool> SetLogLevelAsync(string sessionId, string level, CancellationToken cancellationToken)
            => Task.FromResult(_records.ContainsKey(sessionId));

        public Task<McpPollResult> PollAsync(McpPollRequest request, CancellationToken cancellationToken)
            => Task.FromResult(McpPollResult.Nothing);

        public Task<McpRequestState> UpdateRequestAsync(
            McpActiveRequest request,
            McpRequestOperation operation,
            CancellationToken cancellationToken)
            => Task.FromResult(McpRequestState.Active);
    }
}

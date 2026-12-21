// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public sealed class UnreachableAuthorityTests : IDisposable
{
    private const string ReachableIssuer = "https://reachable.example";
    private const string UnreachableIssuer = "https://unreachable.example";
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PromptResponse = TimeSpan.FromSeconds(5);

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly SettableClock _clock = new();
    private Func<Task<OpenIdConnectConfiguration>> _unreachableFetch =
        static () => Task.FromException<OpenIdConnectConfiguration>(new HttpRequestException("unreachable"));
    private int _unreachableFetches;

    public void Dispose() => _rsa.Dispose();

    [UnitTest]
    public async Task GetConfigurationAsync_AuthorityFailedFirstLoad_IsNotAwaitedWhileAnotherServes()
    {
        var manager = CreateManager();
        await manager.GetConfigurationAsync(CancellationToken.None);
        var pending = new TaskCompletionSource<OpenIdConnectConfiguration>(TaskCreationOptions.RunContinuationsAsynchronously);
        _unreachableFetch = () => pending.Task;

        await manager.GetConfigurationAsync(CancellationToken.None).WaitAsync(PromptResponse);
        _unreachableFetches.Should().Be(1, "the retry interval has not passed");

        _clock.Advance(RetryInterval);
        var duringRetry = await manager.GetConfigurationAsync(CancellationToken.None).WaitAsync(PromptResponse);
        _unreachableFetches.Should().Be(2);
        duringRetry.Issuer.Should().Be(ReachableIssuer);
        pending.SetCanceled();
    }

    [UnitTest]
    public async Task GetConfigurationAsync_AuthorityRecovers_PublishesItsKeysAfterTheBackgroundRetry()
    {
        var manager = CreateManager();
        await manager.GetConfigurationAsync(CancellationToken.None);
        _unreachableFetch = () => Task.FromResult(OidcSigningTestSupport.Discovery(UnreachableIssuer, Key("recovered")));

        _clock.Advance(RetryInterval);
        await manager.GetConfigurationAsync(CancellationToken.None);
        await manager.GetConfigurationAsync(CancellationToken.None);

        manager.ResolveSigningKeys(UnreachableIssuer).Should().ContainSingle().Which.KeyId.Should().Be("recovered");
    }

    [UnitTest]
    public async Task GetConfigurationAsync_AuthorityTimesOut_StillServesTheReachableAuthority()
    {
        _unreachableFetch = static () => Task.FromException<OpenIdConnectConfiguration>(new TaskCanceledException());

        var configuration = await CreateManager().GetConfigurationAsync(CancellationToken.None);

        configuration.Issuer.Should().Be(ReachableIssuer);
    }

    private MultiAuthorityConfigurationManager CreateManager() => new(
        [
            (ReachableIssuer, _ => Task.FromResult(OidcSigningTestSupport.Discovery(ReachableIssuer, Key("reachable")))),
            (UnreachableIssuer, _ =>
            {
                _unreachableFetches++;
                return _unreachableFetch();
            }),
        ],
        new JwksRefreshOptions { UnknownKidRefreshCooldown = RetryInterval, TimeProvider = _clock });

    private RsaSecurityKey Key(string keyId) => new(_rsa) { KeyId = keyId };

    private sealed class SettableClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan interval) => _now += interval;
    }
}

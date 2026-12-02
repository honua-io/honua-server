// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public sealed class JwksUnknownKidAutoRefreshTests
{
    private const string IssuerA = "https://idp-a.example/v2.0";
    private const string IssuerB = "https://idp-b.example";
    private const string AudienceA = "client-a";
    private const string AudienceB = "client-b";

    [UnitTest]
    public async Task ValidateTokenAsync_KeyRotatesMidSession_RefreshesJwksAndValidatesWithoutFailure()
    {
        using var server = new LocalRotatingOidcServer();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var manager = new MultiAuthorityConfigurationManager(
            [server.BaseUrl],
            DiscoveryEndpointPolicy.AllowHttp | DiscoveryEndpointPolicy.AllowPrivateNetworks,
            RefreshOptions(clock));

        var initialConfig = await manager.GetConfigurationAsync(CancellationToken.None);
        server.JwksRequestCount.Should().Be(1);

        var parameters = CreateParameters(server.BaseUrl, manager, initialConfig);
        var handler = new JwksAutoRefreshTokenHandler(manager);

        var tokenV1 = CreateSignedToken(server.BaseUrl, AudienceA, server.CurrentKey);
        var validV1 = await handler.ValidateTokenAsync(tokenV1, parameters);
        validV1.IsValid.Should().BeTrue();
        server.JwksRequestCount.Should().Be(1);

        // Rotate signing key on the mock IdP mid-session without waiting for scheduled refresh.
        var rotatedKey = server.RotateKey("key-2");
        var tokenV2 = CreateSignedToken(server.BaseUrl, AudienceA, rotatedKey);

        var validV2 = await handler.ValidateTokenAsync(tokenV2, parameters);

        validV2.IsValid.Should().BeTrue("unknown kid should trigger an immediate on-demand JWKS refresh");
        server.JwksRequestCount.Should().Be(2);
    }

    [UnitTest]
    public async Task ValidateTokenAsync_UnknownKidBurst_StormThrottlesWithinCooldownAndRecoversAfterCooldown()
    {
        using var rsa1 = RSA.Create(2048);
        using var rsa2 = RSA.Create(2048);
        using var rsaBogus = RSA.Create(2048);
        var key1 = new RsaSecurityKey(rsa1) { KeyId = "key-1" };
        var key2 = new RsaSecurityKey(rsa2) { KeyId = "key-2" };
        var bogusKey = new RsaSecurityKey(rsaBogus) { KeyId = "unknown-kid" };

        var activeKeys = new List<SecurityKey> { key1 };
        var fetchCount = 0;
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var manager = new MultiAuthorityConfigurationManager(
            [(IssuerA, _ =>
            {
                Interlocked.Increment(ref fetchCount);
                return Task.FromResult(CreateDiscovery(IssuerA, activeKeys.ToArray()));
            })],
            RefreshOptions(clock));

        var initialConfig = await manager.GetConfigurationAsync(CancellationToken.None);
        fetchCount.Should().Be(1);

        var parameters = CreateParameters(IssuerA, manager, initialConfig);
        var handler = new JwksAutoRefreshTokenHandler(manager);

        // Burst of 10 unknown-kid tokens within cooldown triggers at most one on-demand refresh.
        for (var i = 0; i < 10; i++)
        {
            var bogusToken = CreateSignedToken(IssuerA, AudienceA, WithKid(bogusKey, $"bogus-kid-{i}"));
            var result = await handler.ValidateTokenAsync(bogusToken, parameters);
            result.IsValid.Should().BeFalse();
        }

        fetchCount.Should().Be(2, "only the first unknown kid in the 30s window may refresh JWKS");

        // Still inside the 30s cooldown: legitimate rotation is throttled until cooldown expires.
        clock.Advance(TimeSpan.FromSeconds(29));
        activeKeys.Add(key2);
        var rotatedToken = CreateSignedToken(IssuerA, AudienceA, key2);
        (await handler.ValidateTokenAsync(rotatedToken, parameters)).IsValid.Should().BeFalse();
        fetchCount.Should().Be(2);

        // Once the 30s cooldown elapses, the next request refreshes and validates cleanly.
        clock.Advance(TimeSpan.FromSeconds(2));
        var recovered = await handler.ValidateTokenAsync(rotatedToken, parameters);
        recovered.IsValid.Should().BeTrue();
        fetchCount.Should().Be(3);
    }

    [UnitTest]
    public async Task ValidateTokenAsync_CooldownIsPerIssuer_ThrottledIssuerDoesNotBlockOtherIssuer()
    {
        using var rsaA = RSA.Create(2048);
        using var rsaB1 = RSA.Create(2048);
        using var rsaB2 = RSA.Create(2048);
        using var rsaBogus = RSA.Create(2048);
        var keyA = new RsaSecurityKey(rsaA) { KeyId = "a-1" };
        var keyB1 = new RsaSecurityKey(rsaB1) { KeyId = "b-1" };
        var keyB2 = new RsaSecurityKey(rsaB2) { KeyId = "b-2" };
        var bogusKey = new RsaSecurityKey(rsaBogus) { KeyId = "bogus" };

        var keysB = new List<SecurityKey> { keyB1 };
        var fetchA = 0;
        var fetchB = 0;
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var manager = new MultiAuthorityConfigurationManager(
            [
                (IssuerA, _ =>
                {
                    Interlocked.Increment(ref fetchA);
                    return Task.FromResult(CreateDiscovery(IssuerA, keyA));
                }),
                (IssuerB, _ =>
                {
                    Interlocked.Increment(ref fetchB);
                    return Task.FromResult(CreateDiscovery(IssuerB, keysB.ToArray()));
                }),
            ],
            RefreshOptions(clock));

        var initialConfig = await manager.GetConfigurationAsync(CancellationToken.None);
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = [IssuerA, IssuerB],
            ValidateAudience = true,
            ValidAudiences = [AudienceA, AudienceB],
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            IssuerSigningKeys = initialConfig.SigningKeys,
        };
        manager.BindIssuerSigningKeys(parameters);
        var handler = new JwksAutoRefreshTokenHandler(manager);

        // Exhaust IssuerA's cooldown with an unknown kid.
        var bogusA = CreateSignedToken(IssuerA, AudienceA, WithKid(bogusKey, "a-bogus"));
        (await handler.ValidateTokenAsync(bogusA, parameters)).IsValid.Should().BeFalse();
        fetchA.Should().Be(2);
        fetchB.Should().Be(1);

        // Rotate IssuerB immediately while IssuerA is still in cooldown.
        keysB.Add(keyB2);
        var rotatedB = CreateSignedToken(IssuerB, AudienceB, keyB2);
        var resultB = await handler.ValidateTokenAsync(rotatedB, parameters);

        resultB.IsValid.Should().BeTrue("IssuerA cooldown must not throttle IssuerB key rotation");
        fetchA.Should().Be(2);
        fetchB.Should().Be(2);
    }

    [UnitTest]
    public async Task ValidateTokenAsync_ConcurrentUnknownKidRequests_CoalesceIntoSingleRefreshAndAllSucceed()
    {
        using var rsa1 = RSA.Create(2048);
        using var rsa2 = RSA.Create(2048);
        var key1 = new RsaSecurityKey(rsa1) { KeyId = "key-1" };
        var key2 = new RsaSecurityKey(rsa2) { KeyId = "key-2" };

        var fetchCount = 0;
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

        var manager = new MultiAuthorityConfigurationManager(
            [(IssuerA, async ct =>
            {
                var call = Interlocked.Increment(ref fetchCount);
                if (call == 1)
                {
                    return CreateDiscovery(IssuerA, key1);
                }

                refreshStarted.TrySetResult();
                await releaseRefresh.Task.WaitAsync(ct).ConfigureAwait(false);
                return CreateDiscovery(IssuerA, key1, key2);
            })],
            RefreshOptions(clock));

        var initialConfig = await manager.GetConfigurationAsync(CancellationToken.None);
        var parameters = CreateParameters(IssuerA, manager, initialConfig);
        var handler = new JwksAutoRefreshTokenHandler(manager);
        var rotatedToken = CreateSignedToken(IssuerA, AudienceA, key2);

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => handler.ValidateTokenAsync(rotatedToken, parameters))
            .ToArray();

        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseRefresh.SetResult();

        var results = await Task.WhenAll(tasks);

        results.Should().AllSatisfy(result => result.IsValid.Should().BeTrue());
        fetchCount.Should().Be(2, "concurrent callers must coalesce onto one in-flight JWKS refresh");
    }

    [UnitTest]
    public async Task ValidateTokenAsync_KnownKidWithInvalidSignatureOrUnknownIssuer_DoesNotTriggerRefresh()
    {
        using var rsaReal = RSA.Create(2048);
        using var rsaForged = RSA.Create(2048);
        var realKey = new RsaSecurityKey(rsaReal) { KeyId = "key-1" };
        var forgedSameKid = new RsaSecurityKey(rsaForged) { KeyId = "key-1" };
        var unknownIssuerKey = new RsaSecurityKey(rsaForged) { KeyId = "evil-kid" };

        var fetchCount = 0;
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var manager = new MultiAuthorityConfigurationManager(
            [(IssuerA, _ =>
            {
                Interlocked.Increment(ref fetchCount);
                return Task.FromResult(CreateDiscovery(IssuerA, realKey));
            })],
            RefreshOptions(clock));

        var initialConfig = await manager.GetConfigurationAsync(CancellationToken.None);
        var parameters = CreateParameters(IssuerA, manager, initialConfig);
        var handler = new JwksAutoRefreshTokenHandler(manager);

        var forgedToken = CreateSignedToken(IssuerA, AudienceA, forgedSameKid);
        var unknownIssuerToken = CreateSignedToken("https://unconfigured.example", AudienceA, unknownIssuerKey);

        (await handler.ValidateTokenAsync(forgedToken, parameters)).IsValid.Should().BeFalse();
        (await handler.ValidateTokenAsync(unknownIssuerToken, parameters)).IsValid.Should().BeFalse();
        fetchCount.Should().Be(1, "neither forged known-kid tokens nor unknown issuers should trigger JWKS refresh");
    }

    [UnitTheory]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(3601, false)]
    [InlineData(1, true)]
    [InlineData(30, true)]
    [InlineData(300, true)]
    public void OptionsValidator_ValidatesUnknownKidRefreshCooldownBounds(int seconds, bool expectedValid)
    {
        var validator = new OidcAuthenticationOptionsValidator(new StubHostEnvironment("Production"));
        var options = new OidcAuthenticationOptions
        {
            Enabled = false,
            TokenValidation = new TokenValidationOptions
            {
                UnknownKidRefreshCooldown = TimeSpan.FromSeconds(seconds),
            },
        };

        var result = validator.Validate(null, options);

        result.Succeeded.Should().Be(expectedValid);
    }

    private static JwksRefreshOptions RefreshOptions(TimeProvider clock) => new()
    {
        UnknownKidRefreshCooldown = TimeSpan.FromSeconds(30),
        TimeProvider = clock,
        Logger = NullLogger.Instance,
    };

    private static RsaSecurityKey WithKid(RsaSecurityKey key, string kid)
        => new(key.Rsa) { KeyId = kid };

    private static TokenValidationParameters CreateParameters(
        string issuer,
        MultiAuthorityConfigurationManager manager,
        OpenIdConnectConfiguration initialConfig)
    {
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = [issuer],
            ValidateAudience = true,
            ValidAudience = AudienceA,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            IssuerSigningKeys = initialConfig.SigningKeys,
        };
        manager.BindIssuerSigningKeys(parameters);
        return parameters;
    }

    private static OpenIdConnectConfiguration CreateDiscovery(string issuer, params SecurityKey[] keys)
    {
        var configuration = new OpenIdConnectConfiguration { Issuer = issuer };
        foreach (var key in keys)
        {
            configuration.SigningKeys.Add(key);
        }

        return configuration;
    }

    private static string CreateSignedToken(string issuer, string audience, SecurityKey key)
    {
        var handler = new JsonWebTokenHandler();
        return handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity([new Claim("sub", "user-1")]),
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        });
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Honua.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

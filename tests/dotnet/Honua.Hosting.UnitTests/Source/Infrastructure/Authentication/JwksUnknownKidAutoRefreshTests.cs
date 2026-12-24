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
        var clock = CreateClock();
        var manager = new MultiAuthorityConfigurationManager(
            [server.BaseUrl],
            DiscoveryEndpointPolicy.AllowHttp | DiscoveryEndpointPolicy.AllowPrivateNetworks,
            RefreshOptions(clock));

        var initialConfig = await manager.GetConfigurationAsync(CancellationToken.None);
        server.JwksRequestCount.Should().Be(1);

        var parameters = CreateParameters(server.BaseUrl, manager, initialConfig);
        var handler = new JwksAutoRefreshTokenHandler(manager);

        var tokenV1 = CreateSignedToken(server.BaseUrl, AudienceA, server.CurrentKey);
        (await handler.ValidateTokenAsync(tokenV1, parameters)).IsValid.Should().BeTrue();
        server.JwksRequestCount.Should().Be(1);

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
        var activeKeys = new List<SecurityKey> { new RsaSecurityKey(rsa1) { KeyId = "key-1" } };
        var key2 = new RsaSecurityKey(rsa2) { KeyId = "key-2" };
        var bogusKey = new RsaSecurityKey(rsaBogus) { KeyId = "unknown-kid" };

        var fetchCount = 0;
        var clock = CreateClock();
        var manager = CreateSingleIssuerManager(clock, () =>
        {
            Interlocked.Increment(ref fetchCount);
            return Task.FromResult(CreateDiscovery(IssuerA, activeKeys.ToArray()));
        });

        var parameters = CreateParameters(IssuerA, manager, await manager.GetConfigurationAsync(CancellationToken.None));
        var handler = new JwksAutoRefreshTokenHandler(manager);

        await SendUnknownKidBurstAsync(handler, parameters, bogusKey);
        fetchCount.Should().Be(2, "only the first unknown kid in the 30s window may refresh JWKS");

        clock.Advance(TimeSpan.FromSeconds(29));
        activeKeys.Add(key2);
        var rotatedToken = CreateSignedToken(IssuerA, AudienceA, key2);
        (await handler.ValidateTokenAsync(rotatedToken, parameters)).IsValid.Should().BeFalse();
        fetchCount.Should().Be(2);

        clock.Advance(TimeSpan.FromSeconds(2));
        (await handler.ValidateTokenAsync(rotatedToken, parameters)).IsValid.Should().BeTrue();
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
        var keysB = new List<SecurityKey> { new RsaSecurityKey(rsaB1) { KeyId = "b-1" } };
        var keyB2 = new RsaSecurityKey(rsaB2) { KeyId = "b-2" };
        var bogusKey = new RsaSecurityKey(rsaBogus) { KeyId = "bogus" };

        var fetchA = new int[1];
        var fetchB = new int[1];
        var manager = new MultiAuthorityConfigurationManager(
            [
                (IssuerA, _ => CountAndReturn(fetchA, CreateDiscovery(IssuerA, keyA))),
                (IssuerB, _ => CountAndReturn(fetchB, CreateDiscovery(IssuerB, keysB.ToArray()))),
            ],
            RefreshOptions(CreateClock()));

        var parameters = CreateMultiIssuerParameters(manager, await manager.GetConfigurationAsync(CancellationToken.None));
        var handler = new JwksAutoRefreshTokenHandler(manager);

        var bogusA = CreateSignedToken(IssuerA, AudienceA, WithKid(bogusKey, "a-bogus"));
        (await handler.ValidateTokenAsync(bogusA, parameters)).IsValid.Should().BeFalse();
        fetchA[0].Should().Be(2);

        keysB.Add(keyB2);
        var rotatedB = CreateSignedToken(IssuerB, AudienceB, keyB2);
        (await handler.ValidateTokenAsync(rotatedB, parameters)).IsValid.Should().BeTrue();
        fetchA[0].Should().Be(2);
        fetchB[0].Should().Be(2);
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
        var manager = new MultiAuthorityConfigurationManager(
            [(IssuerA, async ct =>
            {
                if (Interlocked.Increment(ref fetchCount) == 1)
                {
                    return CreateDiscovery(IssuerA, key1);
                }

                refreshStarted.TrySetResult();
                await releaseRefresh.Task.WaitAsync(ct).ConfigureAwait(false);
                return CreateDiscovery(IssuerA, key1, key2);
            })],
            RefreshOptions(CreateClock()));

        var parameters = CreateParameters(IssuerA, manager, await manager.GetConfigurationAsync(CancellationToken.None));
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

        var fetchCount = new int[1];
        var manager = CreateSingleIssuerManager(
            CreateClock(),
            () => CountAndReturn(fetchCount, CreateDiscovery(IssuerA, realKey)));

        var parameters = CreateParameters(IssuerA, manager, await manager.GetConfigurationAsync(CancellationToken.None));
        var handler = new JwksAutoRefreshTokenHandler(manager);

        var forgedToken = CreateSignedToken(IssuerA, AudienceA, forgedSameKid);
        var unknownIssuerToken = CreateSignedToken("https://unconfigured.example", AudienceA, unknownIssuerKey);

        (await handler.ValidateTokenAsync(forgedToken, parameters)).IsValid.Should().BeFalse();
        (await handler.ValidateTokenAsync(unknownIssuerToken, parameters)).IsValid.Should().BeFalse();
        fetchCount[0].Should().Be(1, "neither forged known-kid tokens nor unknown issuers should trigger JWKS refresh");
    }

    [UnitTest]
    public async Task ValidateTokenAsync_UnknownKidRefreshWithoutPreboundResolver_DoesNotAcceptCrossIssuerSigningKey()
    {
        using var rsaA = RSA.Create(2048);
        using var rsaB = RSA.Create(2048);
        var keyA = new RsaSecurityKey(rsaA) { KeyId = "a-1" };
        var keyB = new RsaSecurityKey(rsaB) { KeyId = "b-1" };

        var manager = new MultiAuthorityConfigurationManager(
            [
                (IssuerA, _ => Task.FromResult(CreateDiscovery(IssuerA, keyA))),
                (IssuerB, _ => Task.FromResult(CreateDiscovery(IssuerB, keyB))),
            ],
            RefreshOptions(CreateClock()));

        await manager.GetConfigurationAsync(CancellationToken.None);
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = [IssuerA, IssuerB],
            ValidateAudience = true,
            ValidAudiences = [AudienceA, AudienceB],
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            IssuerSigningKeys = [keyA],
        };
        var handler = new JwksAutoRefreshTokenHandler(manager);
        var crossSigned = CreateSignedToken(IssuerA, AudienceA, keyB);
        var result = await handler.ValidateTokenAsync(crossSigned, parameters);

        result.IsValid.Should().BeFalse("post-refresh retry must never validate issuer A using issuer B's signing key");
    }

    [UnitTest]
    public async Task ValidateTokenAsync_UnknownKidRefresh_DoesNotAcceptIssuerBKeyWhenIssuerAClaimsIssuerBKid()
    {
        using var rsaA = RSA.Create(2048);
        using var rsaB = RSA.Create(2048);
        var keyA = new RsaSecurityKey(rsaA) { KeyId = "a-1" };
        var keyB = new RsaSecurityKey(rsaB) { KeyId = "b-1" };

        var manager = new MultiAuthorityConfigurationManager(
            [
                (IssuerA, _ => Task.FromResult(CreateDiscovery(IssuerA, keyA))),
                (IssuerB, _ => Task.FromResult(CreateDiscovery(IssuerB, keyB))),
            ],
            RefreshOptions(CreateClock()));

        var parameters = CreateMultiIssuerParameters(manager, await manager.GetConfigurationAsync(CancellationToken.None));
        var handler = new JwksAutoRefreshTokenHandler(manager);

        var crossSigned = CreateSignedToken(IssuerA, AudienceA, keyB);
        var result = await handler.ValidateTokenAsync(crossSigned, parameters);

        result.IsValid.Should().BeFalse("an unknown kid for issuer A must never fall back to issuer B's key");
    }

    [UnitTest]
    public async Task ValidateTokenAsync_MismatchedDiscoveryIssuerOnRefresh_PreservesPreviouslyValidSigningKeys()
    {
        using var rsa = RSA.Create(2048);
        using var rsaOther = RSA.Create(2048);
        var validKey = new RsaSecurityKey(rsa) { KeyId = "valid-1" };
        var rogueKey = new RsaSecurityKey(rsaOther) { KeyId = "rogue-1" };
        var returnMismatch = false;
        var clock = CreateClock();
        var manager = CreateSingleIssuerManager(clock, () =>
            Task.FromResult(returnMismatch
                ? CreateDiscovery("https://other-issuer.example", rogueKey)
                : CreateDiscovery(IssuerA, validKey)));

        var initialConfig = await manager.GetConfigurationAsync(CancellationToken.None);
        var parameters = CreateParameters(IssuerA, manager, initialConfig);
        var handler = new JwksAutoRefreshTokenHandler(manager);

        var validToken = CreateSignedToken(IssuerA, AudienceA, validKey);
        (await handler.ValidateTokenAsync(validToken, parameters)).IsValid.Should().BeTrue();

        returnMismatch = true;
        var unknownKidToken = CreateSignedToken(IssuerA, AudienceA, rogueKey);
        (await handler.ValidateTokenAsync(unknownKidToken, parameters)).IsValid.Should().BeFalse();

        (await handler.ValidateTokenAsync(validToken, parameters)).IsValid.Should().BeTrue(
            "a rejected discovery response must not overwrite cached metadata or drop existing signing keys");
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(300)]
    public void OptionsValidator_AcceptsValidUnknownKidRefreshCooldowns(int seconds)
    {
        ValidateCooldown(seconds).Succeeded.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(3601)]
    public void OptionsValidator_RejectsInvalidUnknownKidRefreshCooldowns(int seconds)
    {
        ValidateCooldown(seconds).Succeeded.Should().BeFalse();
    }

    private static Microsoft.Extensions.Options.ValidateOptionsResult ValidateCooldown(int seconds)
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
        return validator.Validate(null, options);
    }

    private static async Task SendUnknownKidBurstAsync(
        JwksAutoRefreshTokenHandler handler,
        TokenValidationParameters parameters,
        RsaSecurityKey bogusKey)
    {
        for (var i = 0; i < 10; i++)
        {
            var bogusToken = CreateSignedToken(IssuerA, AudienceA, WithKid(bogusKey, $"bogus-kid-{i}"));
            var result = await handler.ValidateTokenAsync(bogusToken, parameters);
            result.IsValid.Should().BeFalse();
        }
    }

    private static MultiAuthorityConfigurationManager CreateSingleIssuerManager(
        TimeProvider clock,
        Func<Task<OpenIdConnectConfiguration>> fetch)
        => new([(IssuerA, _ => fetch())], RefreshOptions(clock));

    private static Task<OpenIdConnectConfiguration> CountAndReturn(
        int[] counter,
        OpenIdConnectConfiguration config)
    {
        Interlocked.Increment(ref counter[0]);
        return Task.FromResult(config);
    }

    private static MutableTimeProvider CreateClock()
        => new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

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

    private static TokenValidationParameters CreateMultiIssuerParameters(
        MultiAuthorityConfigurationManager manager,
        OpenIdConnectConfiguration initialConfig)
    {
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

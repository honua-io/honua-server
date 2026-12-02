// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public sealed class JwksAliasAndStaleRefreshTests
{
    private const string AzureV2Authority = "https://login.microsoftonline.com/contoso-tenant/v2.0";
    private const string AzureV1Issuer = "https://sts.windows.net/contoso-tenant/";
    private const string OtherAuthority = "https://idp-b.example";
    private const string Audience = "honua-api";

    [UnitTest]
    public async Task ValidateTokenAsync_AzureAdV1IssuerAlias_ResolvesKeysAndRefreshesWithoutCrossProviderLeak()
    {
        using var rsaV1 = RSA.Create(2048);
        using var rsaV2 = RSA.Create(2048);
        using var rsaOther = RSA.Create(2048);
        var key1 = new RsaSecurityKey(rsaV1) { KeyId = "az-1" };
        var key2 = new RsaSecurityKey(rsaV2) { KeyId = "az-2" };
        var otherKey = new RsaSecurityKey(rsaOther) { KeyId = "other-1" };

        var azureKeys = new List<SecurityKey> { key1 };
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var manager = CreateAliasedManager(azureKeys, otherKey, clock);
        var config = await manager.GetConfigurationAsync(CancellationToken.None);

        var parameters = CreateParameters([AzureV2Authority, AzureV1Issuer, OtherAuthority], manager, config);
        var handler = new JwksAutoRefreshTokenHandler(manager);

        var v1Initial = CreateSignedToken(AzureV1Issuer, key1);
        var crossSigned = CreateSignedToken(AzureV1Issuer, otherKey);
        (await handler.ValidateTokenAsync(v1Initial, parameters)).IsValid.Should().BeTrue();
        (await handler.ValidateTokenAsync(crossSigned, parameters)).IsValid.Should().BeFalse();

        // Advance past the cooldown triggered by the cross-signed unknown kid, then rotate Azure AD keys.
        clock.Advance(TimeSpan.FromSeconds(31));
        azureKeys.Add(key2);
        var v1Rotated = CreateSignedToken(AzureV1Issuer, key2);
        (await handler.ValidateTokenAsync(v1Rotated, parameters)).IsValid.Should().BeTrue();
    }

    [UnitTest]
    public async Task GetConfigurationAsync_ExpiredCacheWithUnreachableIdp_ServesStaleImmediatelyWithBackoff()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "k-1" };
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var attempts = 0;
        var failureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var manager = CreateFailingRefreshManager(clock, () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                return Task.FromResult(CreateDiscovery(AzureV2Authority, key));
            }

            failureStarted.TrySetResult();
            return Task.FromException<OpenIdConnectConfiguration>(new HttpRequestException("IdP unreachable"));
        });

        (await manager.GetConfigurationAsync(CancellationToken.None)).SigningKeys.Should().ContainSingle();
        clock.Advance(TimeSpan.FromMinutes(15));
        (await manager.GetConfigurationAsync(CancellationToken.None)).SigningKeys.Should().ContainSingle();

        await failureStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        for (var i = 0; i < 5; i++)
        {
            (await manager.GetConfigurationAsync(CancellationToken.None)).SigningKeys.Should().ContainSingle();
        }

        attempts.Should().Be(2, "failed background refresh must back off instead of retrying on every request");
    }

    private static MultiAuthorityConfigurationManager CreateFailingRefreshManager(
        TimeProvider clock,
        Func<Task<OpenIdConnectConfiguration>> fetch)
        => new(
            [(AzureV2Authority, _ => fetch())],
            new JwksRefreshOptions
            {
                UnknownKidRefreshCooldown = TimeSpan.FromSeconds(30),
                AutomaticRefreshInterval = TimeSpan.FromMinutes(10),
                TimeProvider = clock,
                Logger = NullLogger.Instance,
            });

    private static MultiAuthorityConfigurationManager CreateAliasedManager(
        List<SecurityKey> azureKeys,
        SecurityKey otherKey,
        TimeProvider clock)
        => new(
            [
                new AuthoritySource
                {
                    Authority = AzureV2Authority,
                    IssuerAliases = [AzureV1Issuer],
                    FetchAsync = _ => Task.FromResult(CreateDiscovery(AzureV2Authority, azureKeys.ToArray())),
                },
                new AuthoritySource
                {
                    Authority = OtherAuthority,
                    FetchAsync = _ => Task.FromResult(CreateDiscovery(OtherAuthority, otherKey)),
                },
            ],
            new JwksRefreshOptions
            {
                UnknownKidRefreshCooldown = TimeSpan.FromSeconds(30),
                TimeProvider = clock,
                Logger = NullLogger.Instance,
            });

    private static TokenValidationParameters CreateParameters(
        string[] validIssuers,
        MultiAuthorityConfigurationManager manager,
        OpenIdConnectConfiguration config)
    {
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = validIssuers,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            IssuerSigningKeys = config.SigningKeys,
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

    private static string CreateSignedToken(string issuer, SecurityKey key)
        => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = Audience,
            Subject = new ClaimsIdentity([new Claim("sub", "user-1")]),
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        });

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}

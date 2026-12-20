// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
public sealed class PortalCredentialProviderKeyTests
{
    private const string ClientId = "portal-client";
    private const string ProviderKey = "oidc";

    [UnitTest]
    public async Task VerifyForProviderAsync_ProviderRotatesItsSigningKey_AcceptsTokensFromTheNewKey()
    {
        using var provider = new LocalRotatingOidcServer();
        var verifier = CreateVerifier(provider);
        (await VerifyAsync(verifier, provider, provider.BaseUrl)).Should().NotBeNull();

        provider.RotateKey("key-2");

        (await VerifyAsync(verifier, provider, provider.BaseUrl)).Should().NotBeNull();
        provider.JwksRequestCount.Should().Be(2);
    }

    private static Task<PortalCredentialPrincipal?> VerifyAsync(OidcPortalCredentialVerifier verifier, LocalRotatingOidcServer provider, string issuer)
        => verifier.VerifyForProviderAsync(
            ProviderKey,
            OidcSigningTestSupport.SignToken(issuer, ClientId, provider.CurrentKey),
            CancellationToken.None);

    private static OidcPortalCredentialVerifier CreateVerifier(LocalRotatingOidcServer provider)
    {
        var options = Options.Create(new OidcAuthenticationOptions
        {
            Enabled = true,
            RequireHttps = false,
            Generic = new GenericOidcProviderOptions
            {
                Enabled = true,
                Authority = provider.BaseUrl,
                ClientId = ClientId,
            },
        });
        return new OidcPortalCredentialVerifier(
            options,
            new OidcClaimsTransformation(
                options,
                NullLogger<OidcClaimsTransformation>.Instance,
                new ServiceCollection().BuildServiceProvider()),
            OidcConfigurationManagerCache.CreateAllowingPrivateNetworks(),
            NullLogger<OidcPortalCredentialVerifier>.Instance,
            replays: new InMemoryTokenReplayStore());
    }
}

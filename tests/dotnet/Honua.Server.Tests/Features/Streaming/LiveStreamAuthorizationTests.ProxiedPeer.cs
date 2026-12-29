// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Streaming;

public sealed partial class LiveStreamAuthorizationTests
{
    [UnitTest]
    [SecurityTest]
    public async Task Revalidate_ProxiedClientCertificate_PreservesOriginalProxyPeerIpAddress()
    {
        using var cert = CreateSelfSignedClientCertificate("CN=mtls-stream-user");
        await using var services = CreateProxiedClientCertificateServices("10.0.0.10");
        using var scope = services.CreateScope();

        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Headers["X-Client-Cert"] = Convert.ToBase64String(cert.RawData);
        // RemoteIpAddress was rewritten by ForwardedHeaders to the external client IP while
        // OriginalProxyPeerIpAddress retains the trusted proxy transport peer.
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.50");
        context.Items[ClientCertificateHttpContextItems.OriginalProxyPeerIpAddress] = IPAddress.Parse("10.0.0.10");

        var initial = await context.AuthenticateAsync(ClientCertificateAuthenticationDefaults.AuthenticationScheme);
        initial.Succeeded.Should().BeTrue();
        context.User = initial.Principal!;

        (await LiveStreamAuthorizationFilter.RevalidateAsync(
            context,
            ClientCertificateAuthenticationDefaults.AuthenticationScheme,
            CancellationToken.None))
            .Should().BeTrue("proxied mTLS streams must retain the original trusted proxy peer IP during revalidation");

        // Untrusted proxy peer IP must still fail closed on revalidation.
        context.Items[ClientCertificateHttpContextItems.OriginalProxyPeerIpAddress] = IPAddress.Parse("198.51.100.99");
        (await LiveStreamAuthorizationFilter.RevalidateAsync(
            context,
            ClientCertificateAuthenticationDefaults.AuthenticationScheme,
            CancellationToken.None))
            .Should().BeFalse();
    }

    [UnitTest]
    [SecurityTest]
    public async Task Revalidate_ProxiedLoopbackRemoteIp_PreservesOriginalProxyPeerIpForTransportPeerCheck()
    {
        ClientReach? observedReach = null;
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "alice")],
            PortalTokenAuthenticationExtensions.PortalTokenScheme));
        var authentication = Substitute.For<IAuthenticationService>();
        authentication.AuthenticateAsync(Arg.Any<HttpContext>(), Arg.Any<string>())
            .Returns(call =>
            {
                var checkContext = call.ArgAt<HttpContext>(0);
                observedReach = ClientConnection.From(checkContext).Reach;
                return AuthenticateResult.Success(new AuthenticationTicket(
                    user,
                    PortalTokenAuthenticationExtensions.PortalTokenScheme));
            });

        await using var services = CreatePortalStreamServices(authentication);
        var context = new DefaultHttpContext { RequestServices = services, User = user };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Items[ClientCertificateHttpContextItems.OriginalProxyPeerIpAddress] = IPAddress.Parse("10.0.0.10");

        var valid = await LiveStreamAuthorizationFilter.RevalidateAsync(
            context,
            PortalTokenAuthenticationExtensions.PortalTokenScheme,
            CancellationToken.None);

        valid.Should().BeTrue();
        observedReach.Should().Be(ClientReach.Network,
            "forwarded loopback RemoteIpAddress behind a non-loopback proxy must not be treated as direct loopback");
    }

    private static X509Certificate2 CreateSelfSignedClientCertificate(string subjectName)
    {
        using var rsa = RSA.Create(2048);
        var certRequest = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
    }

    private static ServiceProvider CreateProxiedClientCertificateServices(string trustedProxyNetwork)
    {
        var mtlsOptions = new ClientCertificateAuthenticationOptions
        {
            Mode = ClientCertificateAuthenticationMode.Optional,
            ForwardedCertificate = new ForwardedClientCertificateOptions
            {
                Enabled = true,
                HeaderName = "X-Client-Cert",
                TrustedProxyNetworks = [trustedProxyNetwork],
            },
        };
        var optionsMonitor = Substitute.For<IOptionsMonitor<ClientCertificateAuthenticationOptions>>();
        optionsMonitor.CurrentValue.Returns(mtlsOptions);

        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddSingleton(optionsMonitor);
        registrations.AddSingleton<ClientCertificateExtractor>();
        registrations.AddSingleton(CreateSuccessCertificateValidator());
        registrations.AddSingleton<ClientCertificateAuthenticationDependencies>();
        registrations.AddAuthentication(ClientCertificateAuthenticationDefaults.AuthenticationScheme)
            .AddScheme<AuthenticationSchemeOptions, ClientCertificateAuthenticationHandler>(
                ClientCertificateAuthenticationDefaults.AuthenticationScheme, _ => { });
        return registrations.BuildServiceProvider();
    }

    private static IClientCertificateValidator CreateSuccessCertificateValidator()
    {
        var expectedPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "mtls-user"), new Claim(ClaimTypes.Role, "reader")],
            ClientCertificateAuthenticationDefaults.AuthenticationScheme));
        var validator = Substitute.For<IClientCertificateValidator>();
        validator.ValidateAsync(Arg.Any<X509Certificate2?>(), Arg.Any<CancellationToken>())
            .Returns(ClientCertificateValidationResult.Success(
                expectedPrincipal,
                "profile-1",
                "mapping-1",
                "prod",
                "fingerprint-1",
                "issuer-hash-1",
                30,
                "mtls-user"));
        return validator;
    }
}

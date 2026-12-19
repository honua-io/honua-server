// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class ClientCertificateHardeningTests
{
    [UnitTest]
    public void EvaluateChainOutcome_WithFailedBuildAndNoStatuses_WhenNotFatal_StaysUntrusted()
    {
        var outcome = ClientCertificateValidator.EvaluateChainOutcome(
            built: false,
            statuses: [],
            revocationStatusUnknownIsFatal: false);

        outcome.Should().Be(ChainTrustOutcome.Untrusted);
    }

    [UnitTest]
    public async Task ValidateAsync_WithRevocationModeEnabledAndRequireChainTrustFalse_DoesNotSkipChainValidation()
    {
        using var certificate = ClientCertificateValidationTests.CreateCertificate(
            "CN=Honua Self-Signed",
            uri: "spiffe://honua/prod/admin");
        var options = CreateOptions("prod", new ClientCertificateTrustProfileOptions
        {
            ProfileId = "prod-revocation",
            EnvironmentId = "prod",
            DisplayName = "Prod Revocation",
            AcceptedIssuerSubjects = [certificate.Issuer],
            RequireChainTrust = false,
            ChainRevocationMode = X509RevocationMode.Online,
            RevocationStatusUnknownIsFatal = true,
            PrincipalMappings = [CreateSanMapping("spiffe://honua/prod/admin")],
        });

        var result = await CreateValidator(options).ValidateAsync(certificate);

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().BeOneOf(
            ClientCertificateValidationErrorCode.UntrustedChain,
            ClientCertificateValidationErrorCode.CertificateRevoked);
    }

    [UnitTest]
    public async Task ValidateAsync_WithBlankEnvironmentId_FailsClosed()
    {
        using var certificate = ClientCertificateValidationTests.CreateCertificate(
            "CN=Honua Native Prod",
            uri: "spiffe://honua/prod/admin");
        var options = CreateOptions("   ", new ClientCertificateTrustProfileOptions
        {
            ProfileId = "prod-native",
            EnvironmentId = "prod",
            DisplayName = "Prod Native",
            AcceptedIssuerSubjects = [certificate.Issuer],
            PrincipalMappings = [CreateSanMapping("spiffe://honua/prod/admin")],
        });

        var result = await CreateValidator(options).ValidateAsync(certificate);

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be(ClientCertificateValidationErrorCode.UntrustedIssuer);
    }

    [UnitTest]
    public async Task ValidateAsync_WithColonSeparatedRevocationFingerprint_ReturnsRevokedCode()
    {
        using var certificate = ClientCertificateValidationTests.CreateCertificate(
            "CN=Honua Native Prod",
            uri: "spiffe://honua/prod/admin");
        var colonFingerprint = FormatWithColons(Convert.ToHexString(SHA256.HashData(certificate.RawData)));
        var options = CreateOptions("prod", new ClientCertificateTrustProfileOptions
        {
            ProfileId = "prod-native",
            EnvironmentId = "prod",
            DisplayName = "Prod Native",
            AcceptedIssuerSubjects = [certificate.Issuer],
            PrincipalMappings = [CreateSanMapping("spiffe://honua/prod/admin")],
            Revocations =
            [
                new ClientCertificateRevocationEntryOptions
                {
                    RevocationId = "rev-fp",
                    FingerprintSha256 = colonFingerprint,
                    Reason = "compromised",
                    Actor = "test",
                },
            ],
        });

        var result = await CreateValidator(options).ValidateAsync(certificate);

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be(ClientCertificateValidationErrorCode.CertificateRevoked);
    }

    [UnitTest]
    public async Task ValidateAsync_WithColonSeparatedRevocationSerial_ReturnsRevokedCode()
    {
        using var certificate = ClientCertificateValidationTests.CreateCertificate(
            "CN=Honua Native Prod",
            uri: "spiffe://honua/prod/admin");
        var colonSerial = FormatWithColons(certificate.SerialNumber);
        var options = CreateOptions("prod", new ClientCertificateTrustProfileOptions
        {
            ProfileId = "prod-native",
            EnvironmentId = "prod",
            DisplayName = "Prod Native",
            AcceptedIssuerSubjects = [certificate.Issuer],
            PrincipalMappings = [CreateSanMapping("spiffe://honua/prod/admin")],
            Revocations =
            [
                new ClientCertificateRevocationEntryOptions
                {
                    RevocationId = "rev-serial",
                    Issuer = certificate.Issuer,
                    SerialNumber = colonSerial,
                    Reason = "compromised",
                    Actor = "test",
                },
            ],
        });

        var result = await CreateValidator(options).ValidateAsync(certificate);

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be(ClientCertificateValidationErrorCode.CertificateRevoked);
    }

    [UnitTest]
    public void TrustProfileFromOptions_NormalizesThumbprintColonsWhilePreservingSubjectColons()
    {
        var profile = ClientCertificateTrustProfile.FromOptions(new ClientCertificateTrustProfileOptions
        {
            ProfileId = "colons",
            EnvironmentId = "prod",
            DisplayName = "Colons",
            AcceptedIssuerThumbprints = ["aa:bb:cc:dd"],
            AcceptedIssuerSubjects = ["CN=Org:CA"],
        });

        profile.AcceptedIssuerThumbprints.Should().Equal("AABBCCDD");
        profile.AcceptedIssuerSubjects.Should().Equal("CN=ORG:CA");
    }

    [UnitTest]
    public async Task ValidateAsync_WithSanUriDifferentCase_ReturnsUnmappedIdentity()
    {
        using var certificate = ClientCertificateValidationTests.CreateCertificate(
            "CN=Honua Native Prod",
            uri: "spiffe://honua/prod/Admin");
        var options = CreateOptions("prod", new ClientCertificateTrustProfileOptions
        {
            ProfileId = "prod-native",
            EnvironmentId = "prod",
            DisplayName = "Prod Native",
            AcceptedIssuerSubjects = [certificate.Issuer],
            PrincipalMappings = [CreateSanMapping("spiffe://honua/prod/admin")],
        });

        var result = await CreateValidator(options).ValidateAsync(certificate);

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be(ClientCertificateValidationErrorCode.UnmappedIdentity);
    }

    [UnitTest]
    public async Task InvokeAsync_ForwardedCertificate_WithMultipleNonEmptyHeaders_RejectsAsInvalid()
    {
        using var attackerCert = ClientCertificateValidationTests.CreateCertificate("CN=Attacker", "spiffe://honua/attacker");
        using var realCert = ClientCertificateValidationTests.CreateCertificate("CN=Real", "spiffe://honua/real");
        await AssertMultipleForwardedHeadersRejectedAsync(
            Convert.ToBase64String(attackerCert.Export(X509ContentType.Cert)),
            Convert.ToBase64String(realCert.Export(X509ContentType.Cert)));
    }

    [UnitTest]
    public async Task InvokeAsync_ForwardedCertificate_WithWhitespaceFirstAndValidSecondHeader_RejectsAsInvalid()
    {
        using var realCert = ClientCertificateValidationTests.CreateCertificate("CN=Real", "spiffe://honua/real");
        await AssertMultipleForwardedHeadersRejectedAsync(
            "   ",
            Convert.ToBase64String(realCert.Export(X509ContentType.Cert)));
    }

    private static async Task AssertMultipleForwardedHeadersRejectedAsync(string firstHeader, string secondHeader)
    {
        var context = CreateForwardedContext(IPAddress.Parse("10.0.0.5"), [firstHeader, secondHeader]);
        var nextCalled = false;
        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        ReadResponseBody(context).Should().Contain(ClientCertificateErrorCodes.ForwardedCertificateInvalid);
    }

    [UnitTest]
    public async Task InvokeAsync_ForwardedCertificate_WithNullOriginalProxyPeerIp_RejectsEvenWhenRewrittenRemoteIpIsTrusted()
    {
        using var certificate = ClientCertificateValidationTests.CreateCertificate("CN=Spoofed", "spiffe://honua/spoofed");
        var context = CreateForwardedContext(
            IPAddress.Parse("10.0.0.5"),
            [Convert.ToBase64String(certificate.Export(X509ContentType.Cert))]);
        context.Items[ClientCertificateHttpContextItems.OriginalProxyPeerIpAddress] = null;
        var nextCalled = false;
        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        ReadResponseBody(context).Should().Contain(ClientCertificateErrorCodes.ForwardedCertificateUntrusted);
    }

    [UnitTest]
    public void ApplyConfigured_WithDisjointAcceptedIssuerSubjects_DisablesProfileInsteadOfWideningTrust()
    {
        var stored = ClientCertificateTrustProfile.FromOptions(new ClientCertificateTrustProfileOptions
        {
            ProfileId = "partner",
            EnvironmentId = "prod",
            DisplayName = "Partner",
            AcceptedIssuerSubjects = ["CN=Alpha CA"],
            AcceptedIssuerThumbprints = ["AABBCCDD"],
            RequireChainTrust = true,
        });
        var configured = ClientCertificateTrustProfile.FromOptions(new ClientCertificateTrustProfileOptions
        {
            ProfileId = "partner",
            EnvironmentId = "prod",
            DisplayName = "Partner",
            AcceptedIssuerSubjects = ["CN=Beta CA"],
            AcceptedIssuerThumbprints = ["AABBCCDD"],
            RequireChainTrust = true,
        });

        var merged = PostgresClientCertificateTrustStore.ApplyConfigured(stored, configured);

        merged.Enabled.Should().BeFalse();
        merged.AcceptedIssuerSubjects.Should().BeEmpty();
    }

    private static ClientCertificateAuthenticationOptions CreateOptions(
        string environmentId,
        ClientCertificateTrustProfileOptions profile)
        => new()
        {
            Mode = ClientCertificateAuthenticationMode.Optional,
            EnvironmentId = environmentId,
            TrustProfiles = [profile],
        };

    private static ClientCertificatePrincipalMappingOptions CreateSanMapping(string sanUri)
        => new()
        {
            MappingId = "map-1",
            MatchType = ClientCertificateIdentityType.SanUri,
            MatchValue = sanUri,
            PrincipalId = "native-prod-admin",
            DisplayName = "Native Prod Admin",
            Roles = ["admin"],
        };

    private static ClientCertificateValidator CreateValidator(ClientCertificateAuthenticationOptions options)
        => new(
            new ClientCertificateValidationTests.TestOptionsMonitor<ClientCertificateAuthenticationOptions>(options),
            new InMemoryClientCertificateTrustStore(Options.Create(options)));

    private static DefaultHttpContext CreateForwardedContext(IPAddress remoteIp, string[] headerValues)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
        };
        context.Connection.RemoteIpAddress = remoteIp;
        context.Request.Headers["X-Forwarded-Client-Cert"] = headerValues;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static ClientCertificateEnforcementMiddleware CreateMiddleware(RequestDelegate next)
    {
        var options = new ClientCertificateAuthenticationOptions
        {
            Mode = ClientCertificateAuthenticationMode.Optional,
            EnvironmentId = "prod",
            ForwardedCertificate = new ForwardedClientCertificateOptions
            {
                Enabled = true,
                HeaderName = "X-Forwarded-Client-Cert",
                Encoding = ForwardedClientCertificateEncoding.Base64Der,
                TrustedProxyNetworks = ["10.0.0.0/24"],
            },
        };
        var monitor = new ClientCertificateValidationTests.TestOptionsMonitor<ClientCertificateAuthenticationOptions>(options);
        var extractor = new ClientCertificateExtractor(monitor);
        var validator = new ClientCertificateValidator(monitor, new InMemoryClientCertificateTrustStore(Options.Create(options)));
        return new ClientCertificateEnforcementMiddleware(
            next,
            extractor,
            validator,
            monitor,
            NullLogger<ClientCertificateEnforcementMiddleware>.Instance);
    }

    private static string ReadResponseBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static string FormatWithColons(string hex)
        => string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(index => hex.Substring(index * 2, 2)));
}

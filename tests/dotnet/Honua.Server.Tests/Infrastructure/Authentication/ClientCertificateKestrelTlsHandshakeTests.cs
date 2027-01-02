// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed partial class ClientCertificateKestrelTlsHandshakeTests
{
    private const string TrustedCaSubject = "CN=Honua Kestrel mTLS Test CA";
    private const string UntrustedCaSubject = "CN=Honua Kestrel Untrusted CA";
    private const string AdminSanUri = "spiffe://honua/prod/kestrel-admin";
    private const string AdminPrincipalId = "native-prod-admin";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/ping")]
    public async Task DirectKestrelTls_ValidClientCertificate_SucceedsAndProjectsMappedPrincipal()
    {
        using var ca = CreateCertificateAuthority(TrustedCaSubject);
        using var serverCert = CreateServerCertificate(ca);
        using var clientCert = CreateValidClientCertificate(ca, "CN=kestrel-admin", AdminSanUri);
        var logger = new ClientCertificateTlsObservationTests.RecordingLogger();

        await using var host = await StartTlsEnforcingServerAsync(ca, serverCert, logger);
        using var client = CreateTlsClient(serverCert, clientCert);

        using var response = await client.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("principalId").GetString().Should().Be(AdminPrincipalId);
        doc.RootElement.GetProperty("isAdmin").GetBoolean().Should().BeTrue();
        logger.Events.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/ping")]
    public async Task DirectKestrelTls_NoClientCertificate_RequiredForAdmin_Returns401Missing()
    {
        using var ca = CreateCertificateAuthority(TrustedCaSubject);
        using var serverCert = CreateServerCertificate(ca);
        var logger = new ClientCertificateTlsObservationTests.RecordingLogger();

        await using var host = await StartTlsEnforcingServerAsync(ca, serverCert, logger);
        using var client = CreateTlsClient(serverCert, clientCertificate: null);

        using var response = await client.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("code").GetString().Should().Be("client_certificate_missing");
        logger.Events.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/ping")]
    public async Task DirectKestrelTls_ExpiredClientCertificate_RejectedAtTlsAndObserved()
    {
        using var ca = CreateCertificateAuthority(TrustedCaSubject);
        using var serverCert = CreateServerCertificate(ca);
        using var expiredClientCert = CreateExpiredClientCertificate(ca, "CN=kestrel-expired", AdminSanUri);
        var logger = new ClientCertificateTlsObservationTests.RecordingLogger();

        await using var host = await StartTlsEnforcingServerAsync(ca, serverCert, logger);
        using var client = CreateTlsClient(serverCert, expiredClientCert);

        var act = async () => await client.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");
        await act.Should().ThrowAsync<HttpRequestException>();

        var fields = logger.Events.Should().ContainSingle().Subject;
        fields["LeafSha256"].Should().Be(expiredClientCert.GetCertHashString(HashAlgorithmName.SHA256));
        ((X509ChainStatusFlags)fields["ChainStatus"]!).Should().HaveFlag(X509ChainStatusFlags.NotTimeValid);
        fields["Accepted"].Should().Be(false);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/ping")]
    public async Task DirectKestrelTls_UntrustedClientCertificate_RejectedAtTlsAndObserved()
    {
        using var trustedCa = CreateCertificateAuthority(TrustedCaSubject);
        using var untrustedCa = CreateCertificateAuthority(UntrustedCaSubject);
        using var serverCert = CreateServerCertificate(trustedCa);
        using var untrustedClientCert = CreateValidClientCertificate(untrustedCa, "CN=kestrel-untrusted", AdminSanUri);
        var logger = new ClientCertificateTlsObservationTests.RecordingLogger();

        await using var host = await StartTlsEnforcingServerAsync(trustedCa, serverCert, logger);
        using var client = CreateTlsClient(serverCert, untrustedClientCert);

        var act = async () => await client.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");
        await act.Should().ThrowAsync<HttpRequestException>();

        var fields = logger.Events.Should().ContainSingle().Subject;
        fields["LeafSha256"].Should().Be(untrustedClientCert.GetCertHashString(HashAlgorithmName.SHA256));
        var chainStatus = (X509ChainStatusFlags)fields["ChainStatus"]!;
        chainStatus.Should().NotBe(X509ChainStatusFlags.NoError);
        (chainStatus.HasFlag(X509ChainStatusFlags.UntrustedRoot) ||
         chainStatus.HasFlag(X509ChainStatusFlags.PartialChain)).Should().BeTrue(
            "a certificate from an unknown CA must report UntrustedRoot or PartialChain, got {0}",
            chainStatus);
        fields["Accepted"].Should().Be(false);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/ping")]
    public async Task DirectKestrelTls_ExpiredClientCertificate_AppLayerRejectsWith401Expired()
    {
        using var ca = CreateCertificateAuthority(TrustedCaSubject);
        using var serverCert = CreateServerCertificate(ca);
        using var expiredClientCert = CreateExpiredClientCertificate(ca, "CN=kestrel-expired-app", AdminSanUri);
        var logger = new ClientCertificateTlsObservationTests.RecordingLogger();

        await using var host = await StartAppEnforcingServerAsync(ca, serverCert, logger);
        using var client = CreateTlsClient(serverCert, expiredClientCert);

        using var response = await client.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("code").GetString().Should().Be("client_certificate_expired");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/ping")]
    public async Task DirectKestrelTls_UntrustedClientCertificate_AppLayerRejectsWith401UntrustedIssuer()
    {
        using var trustedCa = CreateCertificateAuthority(TrustedCaSubject);
        using var untrustedCa = CreateCertificateAuthority(UntrustedCaSubject);
        using var serverCert = CreateServerCertificate(trustedCa);
        using var untrustedClientCert = CreateValidClientCertificate(untrustedCa, "CN=kestrel-untrusted-app", AdminSanUri);
        var logger = new ClientCertificateTlsObservationTests.RecordingLogger();

        await using var host = await StartAppEnforcingServerAsync(trustedCa, serverCert, logger);
        using var client = CreateTlsClient(serverCert, untrustedClientCert);

        using var response = await client.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("code").GetString().Should().Be("client_certificate_untrusted_issuer");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/ping")]
    public async Task DirectKestrelTls_PrivateCaInCustomTrustAnchorCertificates_CompletesHandshakeAndValidates()
    {
        using var privateCa = CreateCertificateAuthority(TrustedCaSubject);
        using var serverCert = CreateServerCertificate(privateCa);
        using var clientCert = CreateValidClientCertificate(privateCa, "CN=kestrel-private-ca", AdminSanUri);
        var logger = new ClientCertificateTlsObservationTests.RecordingLogger();

        await using var host = await StartDirectPrivateCaServerAsync(privateCa, serverCert, logger);
        using var client = CreateTlsClient(serverCert, clientCert);

        using var response = await client.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("principalId").GetString().Should().Be(AdminPrincipalId);
        doc.RootElement.GetProperty("isAdmin").GetBoolean().Should().BeTrue();
        logger.Events.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/ping")]
    public async Task DirectKestrelTls_PrivateCaAddedAtRuntimeToTrustStore_CompletesHandshakeAndValidates()
    {
        using var privateCa = CreateCertificateAuthority(TrustedCaSubject);
        using var serverCert = CreateServerCertificate(privateCa);
        using var clientCert = CreateValidClientCertificate(privateCa, "CN=kestrel-runtime-ca", AdminSanUri);
        var logger = new ClientCertificateTlsObservationTests.RecordingLogger();

        await using var host = await StartDirectPrivateCaServerAsync(configuredCa: null, serverCert, logger);
        var trustStore = host.Services.GetRequiredService<IClientCertificateTrustStore>();
        await trustStore.UpsertProfileAsync(BuildRuntimeTrustProfile(privateCa));

        using (var client = CreateTlsClient(serverCert, clientCert))
        {
            using var response = await client.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("principalId").GetString().Should().Be(AdminPrincipalId);
            doc.RootElement.GetProperty("isAdmin").GetBoolean().Should().BeTrue();
        }

        await trustStore.DisableProfileAsync("kestrel-runtime-prod");

        using (var disabledClient = CreateTlsClient(serverCert, clientCert))
        {
            var act = async () => await disabledClient.GetAsync($"{host.BaseUrl}/api/v1/admin/ping");
            await act.Should().ThrowAsync<HttpRequestException>();
        }
    }
}

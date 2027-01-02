// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public sealed partial class ClientCertificateTlsObservationTests
{
    [UnitTest]
    public async Task CustomAnchors_UntrustedLeafWithAiaUrl_DoesNotDownloadIssuerCertificates()
    {
        using var trustedKey = RSA.Create(2048);
        using var trustedCa = CreateCertificateAuthority("CN=Honua Trusted Custom CA", trustedKey);
        using var rogueKey = RSA.Create(2048);
        using var rogueCa = CreateCertificateAuthority("CN=Honua Rogue CA", rogueKey);
        await using var aiaProbe = new LoopbackConnectionProbe();
        using var leafWithAia = IssueLeafWithAiaUrl(
            "CN=Honua AIA Probe Leaf",
            new CertificateIssuer(rogueCa, rogueKey),
            $"http://127.0.0.1:{aiaProbe.Port}/issuer.cer");

        var authOptions = CreateSingleAnchorOptions("prod-aia-guard", trustedCa.ExportCertificatePem());
        var monitor = new StaticOptionsMonitor(authOptions);
        var trustStore = new InMemoryClientCertificateTrustStore(Options.Create(authOptions));
        var httpsOptions = ConfigureWithContext(monitor, trustStore);

        using var osChain = BuildOsChain(leafWithAia);
        httpsOptions.ClientCertificateValidation!(leafWithAia, osChain, SslPolicyErrors.RemoteCertificateChainErrors)
            .Should().BeFalse();

        var validator = new ClientCertificateValidator(monitor, trustStore);
        var result = await validator.ValidateAsync(leafWithAia);
        result.Succeeded.Should().BeFalse();

        await aiaProbe.StopAsync();
        aiaProbe.AcceptedConnections.Should().Be(0,
            "chain building must not perform outbound AIA issuer downloads during TLS or validation");
    }

    [UnitTest]
    public async Task CustomAnchors_ProfileAddedAtRuntimeInTrustStore_IsAcceptedAndDisabledProfileIsRejected()
    {
        using var caKey = RSA.Create(2048);
        using var privateCa = CreateCertificateAuthority("CN=Honua Runtime CA", caKey);
        using var leaf = IssueSignedLeaf("CN=Honua Runtime Leaf", new CertificateIssuer(privateCa, caKey),
            DateTimeOffset.UtcNow.AddDays(5));
        using var osChain = BuildOsChain(leaf);

        var authOptions = new ClientCertificateAuthenticationOptions
        {
            Mode = ClientCertificateAuthenticationMode.Optional,
            EnvironmentId = "prod",
            TrustProfiles = [],
        };
        var monitor = new StaticOptionsMonitor(authOptions);
        var trustStore = new InMemoryClientCertificateTrustStore(Options.Create(authOptions));
        var httpsOptions = ConfigureWithContext(monitor, trustStore);

        httpsOptions.ClientCertificateValidation!(leaf, osChain, SslPolicyErrors.RemoteCertificateChainErrors)
            .Should().BeFalse("no runtime profile has been added yet");

        await trustStore.UpsertProfileAsync(ClientCertificateTrustProfile.FromOptions(
            CreateAnchorProfileOptions("runtime-ca", privateCa.ExportCertificatePem())));

        httpsOptions.ClientCertificateValidation!(leaf, osChain, SslPolicyErrors.RemoteCertificateChainErrors)
            .Should().BeTrue("a private CA added at runtime via IClientCertificateTrustStore must pass TLS");

        await trustStore.DisableProfileAsync("runtime-ca");

        httpsOptions.ClientCertificateValidation!(leaf, osChain, SslPolicyErrors.RemoteCertificateChainErrors)
            .Should().BeFalse("disabling the runtime profile must fail closed at TLS");
    }

    [UnitTest]
    public void CustomAnchors_IntermediatePresentedInChain_ValidatesAgainstConfiguredRoot()
    {
        using var rootKey = RSA.Create(2048);
        using var rootCa = CreateCertificateAuthority("CN=Honua Root CA", rootKey);
        using var intermediateKey = RSA.Create(2048);
        using var intermediateCa = IssueIntermediateCa(
            "CN=Honua Intermediate CA",
            new CertificateIssuer(rootCa, rootKey),
            intermediateKey);
        using var leaf = IssueSignedLeaf(
            "CN=Honua Intermediate Leaf",
            new CertificateIssuer(intermediateCa, intermediateKey),
            DateTimeOffset.UtcNow.AddDays(5));

        using var osChain = new X509Chain();
        osChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        osChain.ChainPolicy.DisableCertificateDownloads = true;
        osChain.ChainPolicy.ExtraStore.Add(intermediateCa);
        osChain.Build(leaf);

        var options = ConfigureWithCustomProfiles(CreateAnchorProfileOptions("root-only", rootCa.ExportCertificatePem()));

        options.ClientCertificateValidation!(leaf, osChain, SslPolicyErrors.RemoteCertificateChainErrors)
            .Should().BeTrue("presented intermediates from the peer chain should validate against a configured root");
    }

    [UnitTest]
    public void CustomAnchors_IntermediateConfiguredAsAnchor_IsTrustedOnlyBesideItsRoot()
    {
        using var rootKey = RSA.Create(2048);
        using var rootCa = CreateCertificateAuthority("CN=Honua Anchor Root CA", rootKey);
        using var intermediateKey = RSA.Create(2048);
        using var intermediateCa = IssueIntermediateCa(
            "CN=Honua Anchor Intermediate CA",
            new CertificateIssuer(rootCa, rootKey),
            intermediateKey);
        using var leaf = IssueSignedLeaf(
            "CN=Honua Anchor Leaf",
            new CertificateIssuer(intermediateCa, intermediateKey),
            DateTimeOffset.UtcNow.AddDays(5));
        using var osChain = BuildOsChain(leaf);
        var intermediateOnly = CreateAnchorProfileOptions("intermediate-only", intermediateCa.ExportCertificatePem());
        var intermediateAndRoot = CreateAnchorProfileOptions("intermediate-and-root", intermediateCa.ExportCertificatePem());
        intermediateAndRoot.CustomTrustAnchorCertificates =
            [.. intermediateAndRoot.CustomTrustAnchorCertificates, rootCa.ExportCertificatePem()];

        ConfigureWithCustomProfiles(intermediateOnly)
            .ClientCertificateValidation!(leaf, osChain, SslPolicyErrors.RemoteCertificateChainErrors)
            .Should().BeFalse("an intermediate without its self-signed root leaves the chain incomplete");
        ConfigureWithCustomProfiles(intermediateAndRoot)
            .ClientCertificateValidation!(leaf, osChain, SslPolicyErrors.RemoteCertificateChainErrors)
            .Should().BeTrue("the configured intermediate completes the chain to the configured root");
    }

    private static ClientCertificateAuthenticationOptions CreateSingleAnchorOptions(string profileId, string anchorPem)
        => new()
        {
            Mode = ClientCertificateAuthenticationMode.Optional,
            EnvironmentId = "prod",
            TrustProfiles = [CreateAnchorProfileOptions(profileId, anchorPem)],
        };

    private static ClientCertificateTrustProfileOptions CreateAnchorProfileOptions(string profileId, string anchorPem)
        => new()
        {
            ProfileId = profileId,
            EnvironmentId = "prod",
            Enabled = true,
            RequireChainTrust = true,
            CustomTrustAnchorCertificates = [anchorPem],
        };

    private static HttpsConnectionAdapterOptions ConfigureWithContext(
        StaticOptionsMonitor monitor,
        IClientCertificateTrustStore trustStore)
    {
        var httpsOptions = new HttpsConnectionAdapterOptions
        {
            ClientCertificateMode = ClientCertificateMode.AllowCertificate,
        };
        ClientCertificateTlsObservation.Configure(httpsOptions, new RecordingLogger(),
            new ClientCertificateTlsValidationContext(monitor, trustStore));
        return httpsOptions;
    }

    private static X509Certificate2 IssueIntermediateCa(string subject, CertificateIssuer issuer, RSA intermediateKey)
    {
        var request = new CertificateRequest(subject, intermediateKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var now = DateTimeOffset.UtcNow;
        var serial = RandomNumberGenerator.GetBytes(16);
        return request.Create(issuer.Certificate.SubjectName, X509SignatureGenerator.CreateForRSA(
            issuer.Key, RSASignaturePadding.Pkcs1), now.AddDays(-2), now.AddDays(20), serial);
    }

    private static X509Certificate2 IssueLeafWithAiaUrl(string subject, CertificateIssuer issuer, string caIssuersUri)
    {
        using var leafKey = RSA.Create(2048);
        var request = new CertificateRequest(subject, leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier("1.3.6.1.5.5.7.48.2");
            writer.WriteCharacterString(
                UniversalTagNumber.IA5String,
                caIssuersUri,
                new Asn1Tag(TagClass.ContextSpecific, 6));
        }

        request.CertificateExtensions.Add(new X509Extension("1.3.6.1.5.5.7.1.1", writer.Encode(), critical: false));
        var now = DateTimeOffset.UtcNow;
        var serial = RandomNumberGenerator.GetBytes(16);
        using var signed = request.Create(issuer.Certificate.SubjectName, X509SignatureGenerator.CreateForRSA(
            issuer.Key, RSASignaturePadding.Pkcs1), now.AddDays(-2), now.AddDays(5), serial);
        return signed.CopyWithPrivateKey(leafKey);
    }

    private sealed class LoopbackConnectionProbe : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _acceptedConnections;
        private int _stopped;

        public LoopbackConnectionProbe()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = AcceptConnectionsAsync(_cts.Token);
        }

        public int Port { get; }

        public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);

        public async Task StopAsync()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            await _cts.CancelAsync();
            _listener.Stop();
            await _acceptLoop;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _cts.Dispose();
            _listener.Dispose();
        }

        private async Task AcceptConnectionsAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!await TryAcceptOneAsync(cancellationToken))
                {
                    return;
                }
            }
        }

        private async Task<bool> TryAcceptOneAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                Interlocked.Increment(ref _acceptedConnections);
                return true;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return false;
            }
        }
    }
}

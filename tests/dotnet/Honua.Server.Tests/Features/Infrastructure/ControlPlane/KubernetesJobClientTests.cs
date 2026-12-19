// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class KubernetesJobClientTests
{
    [Fact]
    public void CombineApiServerUri_WithRootBase_PrefixesRelativePath()
    {
        var combined = KubernetesApiRequestFactory.CombineApiServerUri(
            new Uri("https://cluster.example"),
            "/apis/batch/v1/namespaces/honua/jobs");

        combined.AbsoluteUri.Should().Be("https://cluster.example/apis/batch/v1/namespaces/honua/jobs");
    }

    [Fact]
    public void CombineApiServerUri_WithTrailingSlashOnBase_ProducesSinglePathSeparator()
    {
        var combined = KubernetesApiRequestFactory.CombineApiServerUri(
            new Uri("https://cluster.example/"),
            "/apis/batch/v1/namespaces/honua/jobs");

        combined.AbsoluteUri.Should().Be("https://cluster.example/apis/batch/v1/namespaces/honua/jobs");
    }

    [Fact]
    public void CombineApiServerUri_WithPathPrefix_PreservesBasePath()
    {
        var combined = KubernetesApiRequestFactory.CombineApiServerUri(
            new Uri("https://proxy.example/k8s"),
            "/apis/batch/v1/namespaces/honua/jobs");

        combined.AbsoluteUri.Should().Be("https://proxy.example/k8s/apis/batch/v1/namespaces/honua/jobs");
    }

    [Fact]
    public void CombineApiServerUri_WithTrailingSlashOnPathPrefix_ProducesSingleSeparator()
    {
        var combined = KubernetesApiRequestFactory.CombineApiServerUri(
            new Uri("https://proxy.example/k8s/"),
            "/apis/batch/v1/namespaces/honua/jobs");

        combined.AbsoluteUri.Should().Be("https://proxy.example/k8s/apis/batch/v1/namespaces/honua/jobs");
    }

    [Fact]
    public void CombineApiServerUri_DropsBaseQueryAndFragment()
    {
        var combined = KubernetesApiRequestFactory.CombineApiServerUri(
            new Uri("https://proxy.example/k8s?leak=yes#frag"),
            "/apis/batch/v1/namespaces/honua/jobs");

        combined.AbsoluteUri.Should().Be("https://proxy.example/k8s/apis/batch/v1/namespaces/honua/jobs");
    }

    [Fact]
    public void ValidateAgainstTrustedCas_WithNoSslErrors_ReturnsTrueWithoutRebuildingChain()
    {
        var chain = CreateTestChain("CN=TestRoot", "CN=leaf.example");
        using var rootCert = chain.Root;
        using var leafCert = chain.Leaf;

        var roots = new X509Certificate2Collection { rootCert };
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            leafCert, presentedChain: null, SslPolicyErrors.None, roots);
        result.Should().BeTrue();
    }

    [Fact]
    public void ValidateAgainstTrustedCas_ChainsToCustomRoot_ReturnsTrue()
    {
        var chain = CreateTestChain("CN=TestRoot", "CN=leaf.example");
        using var rootCert = chain.Root;
        using var leafCert = chain.Leaf;

        var roots = new X509Certificate2Collection { rootCert };
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            leafCert,
            presentedChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            roots);
        result.Should().BeTrue();
    }

    [Fact]
    public void ValidateAgainstTrustedCas_RejectsHostnameMismatch()
    {
        var chain = CreateTestChain("CN=TestRoot", "CN=leaf.example");
        using var rootCert = chain.Root;
        using var leafCert = chain.Leaf;

        var roots = new X509Certificate2Collection { rootCert };
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            leafCert,
            presentedChain: null,
            SslPolicyErrors.RemoteCertificateNameMismatch,
            roots);
        result.Should().BeFalse();
    }

    [Fact]
    public void ValidateAgainstTrustedCas_RejectsHostnameMismatchEvenWhenChainTrusted()
    {
        var chain = CreateTestChain("CN=TestRoot", "CN=leaf.example");
        using var rootCert = chain.Root;
        using var leafCert = chain.Leaf;

        var roots = new X509Certificate2Collection { rootCert };
        var combined = SslPolicyErrors.RemoteCertificateNameMismatch
            | SslPolicyErrors.RemoteCertificateChainErrors;
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            leafCert, presentedChain: null, combined, roots);
        result.Should().BeFalse();
    }

    [Fact]
    public void ValidateAgainstTrustedCas_RejectsMissingCertificate()
    {
        var chain = CreateTestChain("CN=TestRoot", "CN=leaf.example");
        using var rootCert = chain.Root;
        using var leafCert = chain.Leaf;

        var roots = new X509Certificate2Collection { rootCert };
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            leafCert,
            presentedChain: null,
            SslPolicyErrors.RemoteCertificateNotAvailable,
            roots);
        result.Should().BeFalse();
    }

    [Fact]
    public void ValidateAgainstTrustedCas_RejectsExpiredLeafCertificate()
    {
        var chain = CreateTestChain(
            "CN=TestRoot",
            "CN=leaf.example",
            leafNotBefore: DateTimeOffset.UtcNow.AddDays(-10),
            leafNotAfter: DateTimeOffset.UtcNow.AddDays(-1));
        using var rootCert = chain.Root;
        using var expiredLeaf = chain.Leaf;

        var roots = new X509Certificate2Collection { rootCert };
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            expiredLeaf,
            presentedChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            roots);
        result.Should().BeFalse();
    }

    [Fact]
    public void ValidateAgainstTrustedCas_RejectsLeafNotChainingToTrustedRoot()
    {
        var trustedChain = CreateTestChain("CN=TrustedRoot", "CN=trusted.example");
        using var trustedRoot = trustedChain.Root;
        using var trustedLeafUnused = trustedChain.Leaf;

        var untrustedChain = CreateTestChain("CN=OtherRoot", "CN=other.example");
        using var untrustedRootUnused = untrustedChain.Root;
        using var untrustedLeaf = untrustedChain.Leaf;

        var roots = new X509Certificate2Collection { trustedRoot };
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            untrustedLeaf,
            presentedChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            roots);
        result.Should().BeFalse();
    }

    [Fact]
    public void ValidateAgainstTrustedCas_WithIntermediate_CarriesPresentedIntermediatesForward()
    {
        // Private-PKI clusters commonly present a root→intermediate→leaf chain. The
        // custom trust store only carries the root, so the intermediate has to come
        // from the chain argument or Build() fails with PartialChain.
        var chain = CreateIntermediateChain(
            rootSubject: "CN=TestRoot",
            intermediateSubject: "CN=TestIntermediate",
            leafSubject: "CN=leaf.example");
        using var rootCert = chain.Root;
        using var intermediateCert = chain.Intermediate;
        using var leafCert = chain.Leaf;

        using var presentedChain = new X509Chain();
        presentedChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        presentedChain.ChainPolicy.CustomTrustStore.Add(rootCert);
        presentedChain.ChainPolicy.ExtraStore.Add(intermediateCert);
        presentedChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        presentedChain.Build(leafCert);

        // Trust bundle contains only the root — the intermediate must arrive via
        // the presented chain argument.
        var roots = new X509Certificate2Collection { rootCert };
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            leafCert,
            presentedChain,
            SslPolicyErrors.RemoteCertificateChainErrors,
            roots);

        result.Should().BeTrue("the presented intermediate must be carried into ExtraStore");
    }

    [Fact]
    public void ResolveTrustedCaPath_InClusterAutoDetectFalse_IgnoresProjectedInClusterCa()
    {
        // Simulates a Honua host running inside one Kubernetes cluster (so the projected
        // service-account CA file exists) but targeting a *different* private-CA cluster
        // via explicit ApiServerUrl + CaBundlePath. InClusterAutoDetect=false must cause
        // the configured bundle to be honored; otherwise the adapter silently validates
        // the remote cluster's cert against the local cluster's CA and every call fails.
        var projectedCa = Path.GetTempFileName();
        var configuredCa = Path.GetTempFileName();
        try
        {
            File.WriteAllText(projectedCa, "in-cluster-pem");
            File.WriteAllText(configuredCa, "configured-pem");

            var resolved = KubernetesJobClient.ResolveTrustedCaPath(
                inClusterAutoDetect: false,
                configuredCaBundlePath: configuredCa,
                inClusterCaCertPath: projectedCa);

            resolved.Should().Be(
                configuredCa,
                "InClusterAutoDetect=false must not hijack TLS validation with the local projected CA");
        }
        finally
        {
            File.Delete(projectedCa);
            File.Delete(configuredCa);
        }
    }

    [Fact]
    public void ResolveTrustedCaPath_InClusterAutoDetectTrue_PrefersProjectedInClusterCa()
    {
        var projectedCa = Path.GetTempFileName();
        var configuredCa = Path.GetTempFileName();
        try
        {
            File.WriteAllText(projectedCa, "in-cluster-pem");
            File.WriteAllText(configuredCa, "configured-pem");

            var resolved = KubernetesJobClient.ResolveTrustedCaPath(
                inClusterAutoDetect: true,
                configuredCaBundlePath: configuredCa,
                inClusterCaCertPath: projectedCa);

            resolved.Should().Be(projectedCa);
        }
        finally
        {
            File.Delete(projectedCa);
            File.Delete(configuredCa);
        }
    }

    [Fact]
    public void ResolveTrustedCaPath_InClusterAutoDetectTrueButProjectedCaMissing_FallsBackToConfiguredBundle()
    {
        var configuredCa = Path.GetTempFileName();
        try
        {
            File.WriteAllText(configuredCa, "configured-pem");

            var resolved = KubernetesJobClient.ResolveTrustedCaPath(
                inClusterAutoDetect: true,
                configuredCaBundlePath: configuredCa,
                inClusterCaCertPath: Path.Join(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}"));

            resolved.Should().Be(configuredCa);
        }
        finally
        {
            File.Delete(configuredCa);
        }
    }

    [Fact]
    public void ResolveTrustedCaPath_NoBundlesAvailable_ReturnsNullForOsTrustStore()
    {
        var resolved = KubernetesJobClient.ResolveTrustedCaPath(
            inClusterAutoDetect: false,
            configuredCaBundlePath: null,
            inClusterCaCertPath: Path.Join(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}"));

        resolved.Should().BeNull();
    }

    [Fact]
    public void ValidateAgainstTrustedCas_WithIntermediate_FailsWhenIntermediateUnavailable()
    {
        var chain = CreateIntermediateChain(
            rootSubject: "CN=TestRoot",
            intermediateSubject: "CN=TestIntermediate",
            leafSubject: "CN=leaf.example");
        using var rootCert = chain.Root;
        using var intermediateCert = chain.Intermediate;
        using var leafCert = chain.Leaf;

        var roots = new X509Certificate2Collection { rootCert };

        // No presentedChain → the intermediate isn't discoverable, so the build
        // must fail rather than silently trusting the leaf.
        var result = KubernetesJobClient.ValidateAgainstTrustedCas(
            leafCert,
            presentedChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            roots);

        result.Should().BeFalse();
    }

    [UnitTest]
    public void CreatePrimaryHandler_DisablesAutoRedirect()
    {
        using var handler = KubernetesJobClient.CreatePrimaryHandler(inClusterAutoDetect: false);

        handler.Should().BeOfType<HttpClientHandler>()
            .Which.AllowAutoRedirect.Should().BeFalse();
    }

    private static (X509Certificate2 Root, X509Certificate2 Leaf) CreateTestChain(
        string rootSubject,
        string leafSubject,
        DateTimeOffset? leafNotBefore = null,
        DateTimeOffset? leafNotAfter = null)
    {
        using var rootRsa = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            rootSubject,
            rootRsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        var rootCert = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddYears(-1),
            DateTimeOffset.UtcNow.AddYears(5));

        using var leafRsa = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            leafSubject,
            leafRsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            true));
        var serial = new byte[8];
        Random.Shared.NextBytes(serial);
        var leafCert = leafRequest.Create(
            rootCert,
            leafNotBefore ?? DateTimeOffset.UtcNow.AddDays(-1),
            leafNotAfter ?? DateTimeOffset.UtcNow.AddYears(1),
            serial);

        // The cert produced by .Create() does not carry the private key; we only need
        // validation and chain-building, not signing, so the public cert is sufficient.
        return (rootCert, leafCert);
    }

    private static (X509Certificate2 Root, X509Certificate2 Intermediate, X509Certificate2 Leaf) CreateIntermediateChain(
        string rootSubject,
        string intermediateSubject,
        string leafSubject)
    {
        using var rootRsa = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            rootSubject,
            rootRsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 1, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        var rootCert = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddYears(-1),
            DateTimeOffset.UtcNow.AddYears(5));

        using var intermediateRsa = RSA.Create(2048);
        var intermediateRequest = new CertificateRequest(
            intermediateSubject,
            intermediateRsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        intermediateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        intermediateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        var intermediateSerial = new byte[8];
        Random.Shared.NextBytes(intermediateSerial);
        var intermediatePublic = intermediateRequest.Create(
            rootCert,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(3),
            intermediateSerial);
        var intermediateCert = intermediatePublic.CopyWithPrivateKey(intermediateRsa);
        intermediatePublic.Dispose();

        using var leafRsa = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            leafSubject,
            leafRsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            true));
        var leafSerial = new byte[8];
        Random.Shared.NextBytes(leafSerial);
        var leafCert = leafRequest.Create(
            intermediateCert,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(1),
            leafSerial);

        return (rootCert, intermediateCert, leafCert);
    }

    [UnitTest]
    public async Task GetJobAsync_WhenCallerCancelsErrorBodyRead_PropagatesOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        var factory = new StubHttpClientFactory(new ErrorBodyHandler(new CancellingErrorStream(cts)));
        var requestFactory = new KubernetesApiRequestFactory(
            new StaticOptionsMonitor(new KubernetesExecutionOptions { ApiServerUrl = "https://cluster.example", InClusterAutoDetect = false }));
        var client = new KubernetesJobClient(
            factory,
            requestFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<KubernetesJobClient>.Instance);

        await FluentActions.Awaiting(() => client.GetJobAsync("honua", "job-1", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task GetJobAsync_WhenErrorBodyExceedsLimit_TruncatesInsteadOfBufferingEntirePayload()
    {
        var oversized = new string('x', 200 * 1024);
        var factory = new StubHttpClientFactory(new StaticErrorHandler(System.Net.HttpStatusCode.InternalServerError, oversized));
        var requestFactory = new KubernetesApiRequestFactory(
            new StaticOptionsMonitor(new KubernetesExecutionOptions { ApiServerUrl = "https://cluster.example", InClusterAutoDetect = false }));
        var client = new KubernetesJobClient(
            factory,
            requestFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<KubernetesJobClient>.Instance);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetJobAsync("honua", "job-1", CancellationToken.None));
        ex.Message.Length.Should().BeLessThan(80 * 1024);
    }

    [UnitTest]
    public async Task GetJobAsync_WhenErrorBodyExceedsLimit_StopsReadingBeforeBufferingFullStream()
    {
        var trackingStream = new TrackingErrorStream(totalBytes: 1024 * 1024);
        var factory = new StubHttpClientFactory(new ErrorBodyHandler(trackingStream));
        var requestFactory = new KubernetesApiRequestFactory(
            new StaticOptionsMonitor(new KubernetesExecutionOptions { ApiServerUrl = "https://cluster.example", InClusterAutoDetect = false }));
        var client = new KubernetesJobClient(
            factory,
            requestFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<KubernetesJobClient>.Instance);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetJobAsync("honua", "job-1", CancellationToken.None));
        ex.Message.Should().Contain("...<truncated>");
        trackingStream.BytesRead.Should().BeLessThanOrEqualTo(KubernetesErrorBodyReader.MaxErrorBodyBytes + 1);
    }

    [UnitTest]
    public async Task GetJobAsync_WhenErrorBodyStallsPastClientTimeout_ThrowsOperationCanceled()
    {
        var factory = new StubHttpClientFactory(new ErrorBodyHandler(new StallingErrorStream()), timeout: TimeSpan.FromMilliseconds(150));
        var requestFactory = new KubernetesApiRequestFactory(
            new StaticOptionsMonitor(new KubernetesExecutionOptions { ApiServerUrl = "https://cluster.example", InClusterAutoDetect = false }));
        var client = new KubernetesJobClient(
            factory,
            requestFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<KubernetesJobClient>.Instance);

        await FluentActions.Awaiting(() => client.GetJobAsync("honua", "job-1", CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(3)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task ArgoRolloutsClient_GetRolloutAsync_WhenErrorBodyExceedsLimit_StopsReadingBeforeBufferingFullStream()
    {
        var trackingStream = new TrackingErrorStream(totalBytes: 1024 * 1024);
        var factory = new StubHttpClientFactory(new ErrorBodyHandler(trackingStream));
        var requestFactory = new KubernetesApiRequestFactory(
            new StaticOptionsMonitor(new KubernetesExecutionOptions { ApiServerUrl = "https://cluster.example", InClusterAutoDetect = false }));
        var client = new ArgoRolloutsClient(
            factory,
            requestFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ArgoRolloutsClient>.Instance);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetRolloutAsync("honua", "rollout-1", CancellationToken.None));
        ex.Message.Should().Contain("...<truncated>");
        trackingStream.BytesRead.Should().BeLessThanOrEqualTo(KubernetesErrorBodyReader.MaxErrorBodyBytes + 1);
    }

    private sealed class StaticOptionsMonitor(KubernetesExecutionOptions value)
        : Microsoft.Extensions.Options.IOptionsMonitor<KubernetesExecutionOptions>
    {
        public KubernetesExecutionOptions CurrentValue => value;
        public KubernetesExecutionOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<KubernetesExecutionOptions, string?> listener) => null;
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler, TimeSpan? timeout = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(handler, disposeHandler: false);
            if (timeout.HasValue)
            {
                client.Timeout = timeout.Value;
            }

            return client;
        }
    }

    private sealed class TrackingErrorStream(long totalBytes) : Stream
    {
        private long _position;

        public long BytesRead => _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => totalBytes;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var remaining = totalBytes - _position;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            var toCopy = (int)Math.Min(buffer.Length, remaining);
            buffer.Span[..toCopy].Fill((byte)'e');
            _position += toCopy;
            return ValueTask.FromResult(toCopy);
        }
    }

    private sealed class StallingErrorStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class ErrorBodyHandler(Stream bodyStream) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
            {
                Content = new StreamContent(bodyStream)
            });
    }

    private sealed class StaticErrorHandler(System.Net.HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body)
            });
    }

    private sealed class CancellingErrorStream(CancellationTokenSource cts) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return ValueTask.FromCanceled<int>(cts.Token);
        }
    }
}

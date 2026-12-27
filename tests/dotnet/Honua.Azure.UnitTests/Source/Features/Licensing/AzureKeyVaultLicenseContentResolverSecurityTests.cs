// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Secrets;
using FluentAssertions;
using Honua.Licensing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Azure.UnitTests.Source.Features.Licensing;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.LicenseManagement)]
public sealed class AzureKeyVaultLicenseContentResolverSecurityTests
{
    [UnitTheory]
    [InlineData("azure:keyvault:https://myvault.vault.azure.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://myvault.vault.azure.net/secrets/license-pro/v1")]
    [InlineData("azure:keyvault:https://myvault.vault.azure.net/license-pro")]
    [InlineData("azure:keyvault:https://MYVAULT-1.VAULT.AZURE.NET/secrets/license-pro")]
    [InlineData("azure:keyvault:https://govvault.vault.usgovcloudapi.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://cnvault.vault.azure.cn/secrets/license-pro")]
    [InlineData("azure:keyvault:https://devault.vault.microsoftazure.de/secrets/license-pro")]
    [InlineData("azure:keyvault:https://myhsm.managedhsm.azure.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://govhsm.managedhsm.usgovcloudapi.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://cnhsm.managedhsm.azure.cn/secrets/license-pro")]
    public void CanResolve_AllowedKeyVaultAndManagedHsmHosts_ReturnsTrue(string reference)
    {
        var resolver = new AzureKeyVaultLicenseContentResolver(
            NullLogger<AzureKeyVaultLicenseContentResolver>.Instance,
            _ => throw new InvalidOperationException("CanResolve must not touch the network."));

        resolver.CanResolve(reference).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("azure:keyvault:https://attacker.example/secrets/license-pro")]
    [InlineData("azure:keyvault:https://myvault.vault.azure.net.attacker.example/secrets/license-pro")]
    [InlineData("azure:keyvault:https://evil.sub.vault.azure.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://vault.azure.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://myvault.vault.azure.net./secrets/license-pro")]
    [InlineData("azure:keyvault:https://-myvault.vault.azure.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://myvault-.vault.azure.net/secrets/license-pro")]
    [InlineData("azure:keyvault:http://myvault.vault.azure.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://myvault.vault.azure.net:8443/secrets/license-pro")]
    [InlineData("azure:keyvault:https://user:pass@myvault.vault.azure.net/secrets/license-pro")]
    [InlineData("azure:keyvault:https://169.254.169.254/secrets/license-pro")]
    [InlineData("azure:keyvault:https://127.0.0.1/secrets/license-pro")]
    [InlineData("azure:keyvault:https://[::1]/secrets/license-pro")]
    [InlineData("azure:keyvault:https://localhost/secrets/license-pro")]
    [InlineData("azure:keyvault:https://myvault.vault.azure.net/secrets/license-pro?api-version=7.4")]
    [InlineData("azure:keyvault:https://myvault.vault.azure.net/secrets/license-pro#fragment")]
    public async Task ResolveLicenseContentAsync_DisallowedReference_ReturnsNullWithoutInvokingClientFactory(string reference)
    {
        var factoryCalls = 0;
        var resolver = new AzureKeyVaultLicenseContentResolver(
            NullLogger<AzureKeyVaultLicenseContentResolver>.Instance,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("Disallowed references must never construct a SecretClient.");
            });

        resolver.CanResolve(reference).Should().BeFalse();
        var content = await resolver.ResolveLicenseContentAsync(reference, CancellationToken.None);

        content.Should().BeNull();
        factoryCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task ResolveLicenseContentAsync_SameVaultAuthority_ReusesCachedSecretClient()
    {
        var factoryCalls = 0;
        var resolver = new AzureKeyVaultLicenseContentResolver(
            NullLogger<AzureKeyVaultLicenseContentResolver>.Instance,
            uri =>
            {
                factoryCalls++;
                return new FakeSecretClient(uri.Host + "-payload");
            });

        var first = await resolver.ResolveLicenseContentAsync(
            "azure:keyvault:https://myvault.vault.azure.net/secrets/license-pro",
            CancellationToken.None);
        var second = await resolver.ResolveLicenseContentAsync(
            "azure:keyvault:https://MYVAULT.VAULT.AZURE.NET/secrets/license-pro/v2",
            CancellationToken.None);
        var otherVault = await resolver.ResolveLicenseContentAsync(
            "azure:keyvault:https://othervault.vault.azure.net/secrets/license-pro",
            CancellationToken.None);

        first.Should().Be("myvault.vault.azure.net-payload");
        second.Should().Be("myvault.vault.azure.net-payload");
        otherVault.Should().Be("othervault.vault.azure.net-payload");
        factoryCalls.Should().Be(2);
    }

    [UnitTest]
    public void CreateTransportHandler_DisablesAutoRedirectAndCookies()
    {
        using var handler = AzureKeyVaultLicenseContentResolver.CreateTransportHandler();

        handler.AllowAutoRedirect.Should().BeFalse();
        handler.UseCookies.Should().BeFalse();
    }

    [UnitTest]
    public async Task ResolveLicenseContentAsync_RedirectResponse_IsNotFollowedAndReturnsNull()
    {
        using var handler = new RedirectReturningHandler();
        using var httpClient = new HttpClient(handler);
        using var transport = new HttpClientTransport(httpClient);
        var options = AzureKeyVaultLicenseContentResolver.CreateClientOptions(transport);
        options.Retry.MaxRetries = 0;

        var resolver = new AzureKeyVaultLicenseContentResolver(
            NullLogger<AzureKeyVaultLicenseContentResolver>.Instance,
            uri => new SecretClient(uri, new StaticTokenCredential(), options));

        var content = await resolver.ResolveLicenseContentAsync(
            "azure:keyvault:https://myvault.vault.azure.net/secrets/license-pro",
            CancellationToken.None);

        content.Should().BeNull();
        handler.RequestedUris.Should().ContainSingle();
        handler.RequestedUris[0].Host.Should().Be("myvault.vault.azure.net");
        handler.RequestedUris.Should().NotContain(uri => uri.Host == "attacker.example");
    }

    private sealed class FakeSecretClient(string value) : SecretClient
    {
        public override Task<Response<KeyVaultSecret>> GetSecretAsync(
            string name,
            string? version = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Response.FromValue(new KeyVaultSecret(name, value), new StubResponse()));
    }

    private sealed class RedirectReturningHandler : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri!);
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://attacker.example/steal-token");
            return Task.FromResult(response);
        }
    }

    private sealed class StaticTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new("test-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(new AccessToken("test-token", DateTimeOffset.UtcNow.AddHours(1)));
    }

    private sealed class StubResponse : Response
    {
        public override int Status => 200;

        public override string ReasonPhrase => "OK";

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = string.Empty;

        public override void Dispose()
        {
        }

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
    }
}

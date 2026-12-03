// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Infrastructure.Events;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using ImportHttpClientHelper = Honua.Import.FileImport.ImportHttpClientHelper;

namespace Honua.Server.Tests.Features.Infrastructure.Events;

[Protocol(TestProtocols.TestQuality)]
public sealed class PinnedDnsHandlerSsrfTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [Operation(Operations.TestInfrastructure)]
    [InlineData("http://169.254.169.254/latest/meta-data/")] // AWS/cloud metadata endpoint
    [InlineData("http://10.0.0.5/internal")] // RFC1918 private
    [InlineData("http://172.16.0.1/")] // RFC1918 private
    [InlineData("http://192.168.1.10/router")] // RFC1918 private
    [InlineData("http://127.0.0.1/admin")] // loopback
    [InlineData("http://100.64.0.1/")] // CGNAT (RFC 6598)
    [InlineData("http://[fe80::1]/")] // IPv6 link-local
    [InlineData("http://[::1]/")] // IPv6 loopback
    public async Task PinnedDnsHandler_LiteralBlockedAddress_RejectsBeforeConnect(string url)
    {
        using var handler = PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            WebhookDeliveryHelper.PinnedDnsOptions with
            {
                HostAddressResolver = (_, _) => throw new InvalidOperationException(
                    "Literal IP targets must not trigger DNS resolution.")
            });
        using var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(url));

        AssertBlockedAddress(exception);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PinnedDnsHandler_HostResolvingToCloudMetadataAddress_RejectsBeforeConnect()
    {
        // DNS-rebinding shape: a benign-looking host name resolves to the cloud
        // metadata endpoint. The pinned resolver result must be validated.
        using var handler = PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            WebhookDeliveryHelper.PinnedDnsOptions with
            {
                HostAddressResolver = (_, _) => Task.FromResult(new[] { IPAddress.Parse("169.254.169.254") })
            });
        using var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("https://metadata.attacker.example/latest/meta-data/"));

        AssertBlockedAddress(exception);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PinnedDnsHandler_HostResolvingToMixedPublicAndPrivateAddresses_RejectsBeforeConnect()
    {
        // A single private address in the answer set poisons the whole
        // resolution: the handler must not fall back to the public address.
        using var handler = PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            WebhookDeliveryHelper.PinnedDnsOptions with
            {
                HostAddressResolver = (_, _) => Task.FromResult(new[]
                {
                    IPAddress.Parse("93.184.216.34"),
                    IPAddress.Parse("10.0.0.5")
                })
            });
        using var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("https://rebind.attacker.example/payload"));

        AssertBlockedAddress(exception);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PinnedDnsHandler_HostWithEmptyResolution_RejectsBeforeConnect()
    {
        using var handler = PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            WebhookDeliveryHelper.PinnedDnsOptions with
            {
                HostAddressResolver = (_, _) => Task.FromResult(Array.Empty<IPAddress>())
            });
        using var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("https://unresolvable.example/"));

        AssertBlockedAddress(exception);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ImportHttpClientHandler_LiteralCloudMetadataAddress_RejectsBeforeConnect()
    {
        // The import-from-URL surface delegates to the same pinned-DNS handler;
        // prove the wiring blocks the metadata endpoint end to end.
        using var handler = PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            ImportHttpClientHelper.PinnedDnsOptions);
        using var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("http://169.254.169.254/latest/meta-data/iam/"));

        AssertBlockedAddress(exception);
    }

    private static HttpClient CreateClient(HttpMessageHandler handler)
        => new(handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

    private static void AssertBlockedAddress(HttpRequestException exception)
    {
        var messages = $"{exception.Message} {exception.InnerException?.Message}";
        Assert.Contains(
            FeatureChangeWebhookUrlValidation.DisallowedAddressMessage,
            messages,
            StringComparison.Ordinal);
    }
}

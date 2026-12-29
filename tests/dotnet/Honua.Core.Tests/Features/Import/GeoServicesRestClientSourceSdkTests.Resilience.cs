// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class GeoServicesRestClientSourceSdkTests
{
    private const string SecuredServiceUrl = "https://gis.example.com/gis/rest/services/Secured/FeatureServer";

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GeneratedToken_Upstream498EnvelopeOnCachedToken_EvictsRemintsOnceAndSucceeds()
    {
        var mintCount = 0;
        var handler = new ScriptedHandler(request =>
        {
            if (IsTokenEndpoint(request.RequestUri))
            {
                mintCount++;
                return MintTokenResponse(mintCount);
            }

            if (request.GeoServicesAuthorization == "Bearer minted-1" && request.Attempt >= 3)
            {
                return Json("""{"error":{"code":498,"message":"Invalid token"}}""");
            }

            return Json(request.GeoServicesAuthorization == "Bearer minted-2"
                ? """{"count":20}"""
                : """{"count":10}""");
        });
        var client = CreateClient(handler);
        var credentials = GeneratedTokenCredentials();

        var first = await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials);
        var second = await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials);

        first.Should().Be(10);
        second.Should().Be(20);
        mintCount.Should().Be(2);
        handler.Requests
            .Where(static r => r.Uri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
            .Select(static r => r.GeoServicesAuthorization)
            .Should().Equal("Bearer minted-1", "Bearer minted-1", "Bearer minted-2");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GeneratedToken_Upstream401StatusOnCachedToken_EvictsRemintsOnceAndSucceeds()
    {
        var mintCount = 0;
        var dataRequests = 0;
        var handler = new ScriptedHandler(request =>
        {
            if (IsTokenEndpoint(request.RequestUri))
            {
                mintCount++;
                return MintTokenResponse(mintCount);
            }

            dataRequests++;
            if (dataRequests == 2 && request.GeoServicesAuthorization == "Bearer minted-1")
            {
                return Json("""{"error":{"message":"unauthorized"}}""", HttpStatusCode.Unauthorized);
            }

            return Json(request.GeoServicesAuthorization == "Bearer minted-2"
                ? """{"count":25}"""
                : """{"count":15}""");
        });
        var client = CreateClient(handler);
        var credentials = GeneratedTokenCredentials();

        var first = await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials);
        var second = await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials);

        first.Should().Be(15);
        second.Should().Be(25);
        mintCount.Should().Be(2);
        dataRequests.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GeneratedToken_Upstream403OnCachedToken_EvictsTokenSoNextCallRemints()
    {
        var mintCount = 0;
        var dataRequests = 0;
        var handler = new ScriptedHandler(request =>
        {
            if (IsTokenEndpoint(request.RequestUri))
            {
                mintCount++;
                return MintTokenResponse(mintCount);
            }

            dataRequests++;
            if (dataRequests >= 2 && request.GeoServicesAuthorization == "Bearer minted-1")
            {
                return Json("""{"error":{"message":"forbidden"}}""", HttpStatusCode.Forbidden);
            }

            return Json(request.GeoServicesAuthorization == "Bearer minted-2"
                ? """{"count":30}"""
                : """{"count":10}""");
        });
        var client = CreateClient(handler);
        var credentials = GeneratedTokenCredentials();

        (await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials)).Should().Be(10);

        var denied = await Assert.ThrowsAsync<GeoServicesAuthenticationException>(() =>
            client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials));
        denied.UpstreamStatusCode.Should().Be(403);
        mintCount.Should().Be(1);

        var recovered = await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials);
        recovered.Should().Be(30);
        mintCount.Should().Be(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GeneratedToken_RetryAfterEvictionStill401_ThrowsOnceAndEvictsDeadToken()
    {
        var mintCount = 0;
        var dataRequests = 0;
        var handler = new ScriptedHandler(request =>
        {
            if (IsTokenEndpoint(request.RequestUri))
            {
                mintCount++;
                return MintTokenResponse(mintCount);
            }

            dataRequests++;
            if (dataRequests == 1 || request.GeoServicesAuthorization == "Bearer minted-3")
            {
                return Json("""{"count":99}""");
            }

            return Json("""{"error":{"message":"unauthorized"}}""", HttpStatusCode.Unauthorized);
        });
        var client = CreateClient(handler);
        var credentials = GeneratedTokenCredentials();

        (await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials)).Should().Be(99);

        await Assert.ThrowsAsync<GeoServicesAuthenticationException>(() =>
            client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials));
        mintCount.Should().Be(2);

        (await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials)).Should().Be(99);
        mintCount.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DownloadAttachmentAsync_Upstream498OnCachedToken_EvictsTokenSoNextCallRemints()
    {
        var mintCount = 0;
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new ScriptedHandler(request =>
        {
            if (IsTokenEndpoint(request.RequestUri))
            {
                mintCount++;
                return MintTokenResponse(mintCount);
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
            {
                return Json("""{"count":1}""");
            }

            if (request.GeoServicesAuthorization == "Bearer minted-1")
            {
                return Json("""{"error":{"code":498,"message":"Invalid token"}}""", (HttpStatusCode)498);
            }

            var response = new CallerOwnedHttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return response;
        });
        var client = CreateClient(handler);
        var credentials = GeneratedTokenCredentials();

        await client.QueryFeatureCountAsync(SecuredServiceUrl, 0, null, 5, 0, CancellationToken.None, credentials);
        var expired = await Assert.ThrowsAsync<GeoServicesAuthenticationException>(() =>
            client.DownloadAttachmentAsync(SecuredServiceUrl, 0, 17, 501, 5, 0, CancellationToken.None, credentials));
        expired.UpstreamStatusCode.Should().Be(498);

        await using var download = await client.DownloadAttachmentAsync(
            SecuredServiceUrl, 0, 17, 501, 5, 0, CancellationToken.None, credentials);
        using var buffer = new MemoryStream();
        await download.Content.CopyToAsync(buffer);

        buffer.ToArray().Should().Equal(payload);
        mintCount.Should().Be(2);
    }

    private static bool IsTokenEndpoint(Uri uri)
        => uri.AbsolutePath.EndsWith("/generateToken", StringComparison.Ordinal);

    private static CallerOwnedHttpResponseMessage MintTokenResponse(int sequence)
        => Json($$"""{"token":"minted-{{sequence}}","expires":4102444800000}""");

    private static GeoservicesCredentialDescriptor GeneratedTokenCredentials() => new()
    {
        Mode = GeoservicesAuthenticationModes.GeneratedToken,
        Username = "migration-user",
        Password = "migration-password",
        TokenUrl = "https://gis.example.com/tokens/generateToken"
    };
}

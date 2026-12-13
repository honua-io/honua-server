// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Infrastructure.Authentication;

// A refused credential is never masked by another credential, a blank value or the content type a request claims.
public sealed partial class InvalidApiKeyRejectionTests
{
    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task BlankApiKeyHeader_IsRefusedLikeAnInvalidKey()
    {
        using var client = _fixture.CreateClient();

        // The in-process client drops a zero-length header value, so the server receives a whitespace-only one;
        // the handler tests cover the empty value.
        foreach (var path in new[] { OgcConformance, OgcWmsCapabilities })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("X-API-Key", "   ").Should().BeTrue();

            using var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task RefusedKeyBesideValidOperatorBearer_IsRefused()
    {
        var revokedKey = await IssueRevokedKeyAsync();
        var bearer = IssueOperatorBearer();
        using var client = _fixture.CreateClient();

        foreach (var path in new[] { OgcConformance, OgcWmsCapabilities })
        {
            using var bearerOnly = new HttpRequestMessage(HttpMethod.Get, path);
            bearerOnly.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var bearerOnlyResponse = await client.SendAsync(bearerOnly);
            bearerOnlyResponse.StatusCode.Should().Be(HttpStatusCode.OK, $"{path} with the bearer alone");

            foreach (var (refusedKey, kind) in new[] { (revokedKey, "revoked"), (UnknownManagedKey, "unknown"), ("   ", "blank") })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                request.Headers.TryAddWithoutValidation("X-API-Key", refusedKey).Should().BeTrue();

                using var response = await client.SendAsync(request);

                response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{path} with a valid bearer and a {kind} key");
            }
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task RefusedKeyBesideValidKeyInAnotherHeader_IsRefused()
    {
        var revokedKey = await IssueRevokedKeyAsync();
        var validKey = await IssueKeyAsync(restrictions: null);
        using var client = _fixture.CreateClient();

        var pairs = new (string Header, string Value)[][]
        {
            [("X-API-Key", validKey), ("Authorization", "ApiKey " + revokedKey)],
            [("X-API-Key", validKey), ("Authorization", "ApiKey " + UnknownManagedKey)],
            [("X-API-Key", revokedKey), ("Authorization", "ApiKey " + validKey)],
            [("X-API-Key", "   "), ("Authorization", "ApiKey " + validKey)],
            [("X-API-Key", validKey), (PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader, "Bearer " + revokedKey)],
            [
                (PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader, "Bearer " + validKey),
                (PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader, "Bearer " + revokedKey),
            ],
        };

        foreach (var headers in pairs)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, OgcConformance);
            foreach (var (header, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(header, value).Should().BeTrue();
            }

            using var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(
                HttpStatusCode.Unauthorized,
                string.Join(" + ", headers.Select(static header => header.Header)));
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task ValidQueryTokenBesideRefusedGeoServicesHeader_IsRefused()
    {
        var revokedKey = await IssueRevokedKeyAsync();
        var validKey = await IssueKeyAsync(restrictions: null);
        using var client = _fixture.CreateClient();

        using var besideQueryToken = new HttpRequestMessage(
            HttpMethod.Get,
            $"{OgcConformance}?token={Uri.EscapeDataString(validKey)}");
        besideQueryToken.Headers.Add("X-API-Key", validKey);
        besideQueryToken.Headers.TryAddWithoutValidation(
            PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader,
            "Bearer " + revokedKey).Should().BeTrue();
        using var besideQueryTokenResponse = await client.SendAsync(besideQueryToken);
        besideQueryTokenResponse.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized, "a valid query token does not stand in for the refused header value");

        var readKey = await IssueReadKeyAsync();
        using var queryTokenAlone = await client.GetAsync($"{OgcConformance}?token={Uri.EscapeDataString(readKey)}");
        queryTokenAlone.StatusCode.Should().Be(HttpStatusCode.OK, "the read key alone authenticates in the query");

        using var queryTokenWithRefusedHeader = new HttpRequestMessage(
            HttpMethod.Get,
            $"{OgcConformance}?token={Uri.EscapeDataString(readKey)}");
        queryTokenWithRefusedHeader.Headers.TryAddWithoutValidation(
            PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader,
            "Bearer " + revokedKey).Should().BeTrue();
        using var queryTokenWithRefusedHeaderResponse = await client.SendAsync(queryTokenWithRefusedHeader);
        queryTokenWithRefusedHeaderResponse.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized, "a valid query token does not stand in for a different header value");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task SameKeyInBothApiKeyHeaders_IsOneCredential()
    {
        var validKey = await IssueKeyAsync(restrictions: null);
        using var client = _fixture.CreateClient();

        using var sameKeyTwice = new HttpRequestMessage(HttpMethod.Get, OgcConformance);
        sameKeyTwice.Headers.Add("X-API-Key", validKey);
        sameKeyTwice.Headers.TryAddWithoutValidation("Authorization", "ApiKey " + validKey).Should().BeTrue();
        using var sameKeyResponse = await client.SendAsync(sameKeyTwice);
        sameKeyResponse.StatusCode.Should().Be(HttpStatusCode.OK, "one key sent in both headers is one credential");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task FormerAdminPasswordInGeoServicesHeader_OutsideGeoServices_IsRefusedNotAnonymous()
    {
        using var client = _fixture.CreateClient();

        foreach (var path in new[] { OgcConformance, OgcWmsCapabilities })
        {
            using var current = new HttpRequestMessage(HttpMethod.Get, path);
            current.Headers.TryAddWithoutValidation(
                PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader,
                "Bearer " + WebAppFixture.SharedAdminPassword).Should().BeTrue();
            using var currentResponse = await client.SendAsync(current);
            currentResponse.StatusCode.Should().Be(HttpStatusCode.OK, $"{path} with the current admin password");

            using var former = new HttpRequestMessage(HttpMethod.Get, path);
            former.Headers.TryAddWithoutValidation(
                PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader,
                "Bearer " + WebAppFixture.SharedAdminPassword + "-before-rotation").Should().BeTrue();
            using var formerResponse = await client.SendAsync(former);
            formerResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{path} with a former admin password");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task HttpRoute_RejectedKeyWithGrpcContentType_AnswersTheRouteHttp401()
    {
        using var client = _fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, OgcConformance)
        {
            Content = new ByteArrayContent([]),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.Add("X-API-Key", UnknownManagedKey);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Contains("grpc-status").Should().BeFalse();
        response.Headers.WwwAuthenticate.Should().NotBeEmpty();
    }

    private async Task<string> IssueReadKeyAsync()
    {
        var store = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var issued = await store.CreateAsync(
            "read-key-test",
            ["read:" + WebAppFixture.TestServiceId],
            expiresAt: null,
            createdBy: "test-operator",
            CancellationToken.None);
        return issued.Key;
    }

    private string IssueOperatorBearer()
    {
        var issuance = _fixture.Services.GetRequiredService<OperatorBearerTokenService>().Issue(
            [
                new AdminAuthSessionClaim { Type = System.Security.Claims.ClaimTypes.NameIdentifier, Value = "operator-1" },
                new AdminAuthSessionClaim { Type = System.Security.Claims.ClaimTypes.Role, Value = "admin" },
            ],
            DateTimeOffset.UtcNow.AddMinutes(10));
        return issuance!.Token;
    }
}

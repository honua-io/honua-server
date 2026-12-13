// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Infrastructure.Authentication;

// A presented API key that does not authenticate is refused on anonymous routes too, on every transport.
[Collection("Database")]
[SecurityTest]
[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Security)]
public sealed class InvalidApiKeyRejectionTests(InvalidApiKeyRejectionTests.Host host)
    : IClassFixture<InvalidApiKeyRejectionTests.Host>
{
    private const string OgcConformance = "/ogc/features/conformance";
    private const string GeoServicesCatalog = "/rest/services?f=json";
    private const string OgcWmsCapabilities = "/ogc/services/test/wms?SERVICE=WMS&REQUEST=GetCapabilities";
    private const string GrpcMethod = "/geospatial.v1.SpecService/PlanSpec";
    private const string UnknownManagedKey = "hnua_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private readonly WebAppFixture _fixture = host.Fixture;

    public sealed class Host : IAsyncLifetime
    {
        internal WebAppFixture Fixture { get; } = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder => builder
                .UseSetting("HONUA_DEV_AUTH", "false")
                .UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false")
                .UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword)
                .UseSetting("Oidc:Enabled", "true")
                .UseSetting("Oidc:RequireHttps", "true")
                .UseSetting("Oidc:TokenValidation:SymmetricSigningKey", "invalid-key-rejection-signing-key-at-least-32-chars")
                .UseSetting("Oidc:Generic:Enabled", "true")
                .UseSetting("Oidc:Generic:Authority", "https://idp.example.com")
                .UseSetting("Oidc:Generic:ClientId", "invalid-key-rejection-client")
                .UseSetting("Authentication:OperatorBearer:Enabled", "true")
                .UseSetting("Authentication:OperatorBearer:SigningKey", "invalid-key-rejection-operator-key-at-least-32-bytes"));

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    [Endpoint("GET /rest/services")]
    public async Task AnonymousRoutes_RevokedUnknownOrMalformedHeaderKey_Return401WithoutKeyDetail()
    {
        var revokedKey = await IssueRevokedKeyAsync();
        using var client = _fixture.CreateClient();

        foreach (var path in new[] { OgcConformance, GeoServicesCatalog })
        {
            using var anonymous = await client.GetAsync(path);
            anonymous.StatusCode.Should().Be(HttpStatusCode.OK, "a request without a credential stays anonymous");

            var bodies = new List<string>();
            foreach (var key in new[] { revokedKey, UnknownManagedKey, "not a key" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add("X-API-Key", key);
                using var response = await client.SendAsync(request);

                var body = await response.Content.ReadAsStringAsync();
                if (path == GeoServicesCatalog)
                {
                    // GeoServices answers in its own error envelope: an authentication code, never the catalog.
                    using var document = System.Text.Json.JsonDocument.Parse(body);
                    document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().BeOneOf(401, 498, 499);
                    document.RootElement.TryGetProperty("services", out _).Should().BeFalse();
                }
                else
                {
                    response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{path}: {body}");
                    response.Headers.WwwAuthenticate.Should().NotBeEmpty();
                }

                body.Should().NotContain(key);
                bodies.Add(Normalize(body));
            }

            bodies.Distinct().Should().ContainSingle("a revoked, unknown and malformed key get the same answer");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task AnonymousRoute_RejectedKeyInAuthorizationHeader_Returns401()
    {
        using var client = _fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, OgcConformance);
        request.Headers.Authorization = new AuthenticationHeaderValue("ApiKey", UnknownManagedKey);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    [Endpoint("GET /rest/services")]
    public async Task TokenQueryParameter_RejectedManagedKey_IsRefusedNotAnonymous()
    {
        var revokedKey = await IssueRevokedKeyAsync();
        using var client = _fixture.CreateClient();

        using var ogc = await client.GetAsync($"{OgcConformance}?token={Uri.EscapeDataString(revokedKey)}");
        ogc.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // GeoServices keeps its own invalid-token answer for its token transport.
        using var geoServices = await client.GetAsync($"{GeoServicesCatalog}&token={Uri.EscapeDataString(revokedKey)}");
        var body = await geoServices.Content.ReadAsStringAsync();
        body.Should().Contain("498").And.NotContain("\"services\"");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Endpoint("POST " + GrpcMethod)]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.SpecService/PlanSpec")]
    public async Task Grpc_RejectedApiKey_ReturnsUnauthenticatedStatus()
    {
        using var client = _fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, GrpcMethod)
        {
            Content = new ByteArrayContent([0, 0, 0, 0, 0]),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.Add("X-API-Key", UnknownManagedKey);

        using var response = await client.SendAsync(request);

        response.Headers.GetValues("grpc-status").Single().Should().Be("16");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    [Endpoint("GET /healthz/live")]
    public async Task RejectedKeyWithBearer_IsJudgedAsAKeyNotSkipped()
    {
        var revokedKey = await IssueRevokedKeyAsync();
        using var client = _fixture.CreateClient();
        // An unsigned token naming the operator issuer, and plain junk for the external provider.
        var operatorLookalike = $"{Base64Url("""{"alg":"HS256","typ":"JWT"}""")}.{Base64Url("""{"iss":"honua-operator-bearer","aud":"honua-admin-api"}""")}.c2ln";

        foreach (var path in new[] { OgcConformance, OgcWmsCapabilities, "/healthz/live" })
        {
            foreach (var bearer in new[] { "junk", operatorLookalike })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add("X-API-Key", revokedKey);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

                using var response = await client.SendAsync(request);

                response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{path} with a {bearer.Length}-character bearer");
            }

            using var bothInAuthorization = new HttpRequestMessage(HttpMethod.Get, path);
            bothInAuthorization.Headers.TryAddWithoutValidation("Authorization", new[] { "Bearer junk", "ApiKey " + revokedKey })
                .Should().BeTrue();
            using var bothResponse = await client.SendAsync(bothInAuthorization);
            bothResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{path} with the key in a second Authorization value");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task RepeatedApiKeyHeader_IsRefusedWhicheverValueComesFirst()
    {
        var revokedKey = await IssueRevokedKeyAsync();
        var validKey = await IssueKeyAsync(restrictions: null);
        using var client = _fixture.CreateClient();

        using var valid = new HttpRequestMessage(HttpMethod.Get, OgcConformance);
        valid.Headers.Add("X-API-Key", validKey);
        using var validResponse = await client.SendAsync(valid);
        validResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        foreach (var values in new[] { new[] { "", revokedKey }, new[] { validKey, revokedKey } })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, OgcConformance);
            request.Headers.TryAddWithoutValidation("X-API-Key", values).Should().BeTrue();

            using var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task TokenQueryParameter_KeyLikeOrConflictingValues_AreRefusedNotAnonymous()
    {
        var revokedKey = await IssueRevokedKeyAsync();
        using var client = _fixture.CreateClient();
        var queries = new[]
        {
            $"?token={Uri.EscapeDataString(revokedKey.ToUpperInvariant())}",
            $"?token={Uri.EscapeDataString(" " + revokedKey)}",
            $"?token={Uri.EscapeDataString(revokedKey)}&token=another-value",
        };

        foreach (var query in queries)
        {
            using var response = await client.GetAsync(OgcConformance + query);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, query.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task RestrictedKeyOrMissingSetup_AnswerLikeAnUnknownKey()
    {
        // The in-process client has no address, so an IP-restricted key is refused for this request.
        var restrictedKey = await IssueKeyAsync(new AdminApiKeyRestrictions(AllowedReferrers: null, AllowedIpRanges: ["192.0.2.0/24"]));
        using var client = _fixture.CreateClient();

        var bodies = new List<string>();
        foreach (var key in new[] { restrictedKey, UnknownManagedKey })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, OgcConformance);
            request.Headers.Add("X-API-Key", key);
            using var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContainAny("origin", "network", "not configured");
            bodies.Add(Normalize(body));
        }

        bodies.Distinct().Should().ContainSingle("a refused restricted key must not confirm that the key exists");
    }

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

    private async Task<string> IssueKeyAsync(AdminApiKeyRestrictions? restrictions)
    {
        var store = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var issued = await store.CreateAsync(
            "active-key-test",
            ["admin:*"],
            expiresAt: null,
            createdBy: "test-operator",
            restrictions,
            CancellationToken.None);
        return issued.Key;
    }

    private static string Base64Url(string json)
        => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<string> IssueRevokedKeyAsync()
    {
        var store = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var issued = await store.CreateAsync(
            "revoked-key-test",
            ["admin:*"],
            expiresAt: null,
            createdBy: "test-operator",
            CancellationToken.None);
        await store.RevokeAsync(issued.Record.Id, CancellationToken.None);
        return issued.Key;
    }

    // Error envelopes carry a per-request trace id; the rest of the answer must not vary with the key.
    private static string Normalize(string body)
        => System.Text.RegularExpressions.Regex.Replace(
            body,
            "\"(traceId|correlationId|requestId|instance|timestamp)\"\\s*:\\s*\"[^\"]*\"|(CorrelationId|Timestamp): [^\"]*",
            string.Empty);
}

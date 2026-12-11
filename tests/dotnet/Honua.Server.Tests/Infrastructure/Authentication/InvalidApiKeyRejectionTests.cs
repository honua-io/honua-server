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
                .UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword));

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

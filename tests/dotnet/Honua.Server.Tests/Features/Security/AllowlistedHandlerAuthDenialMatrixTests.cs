// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Security;

// Companion matrix to AuthorizedRouteAnonymousDenialMatrixTests covering handler-authed
// route families that sit in route-authorization-allowlist.txt (classification != "authorized").
[Collection("Database")]
[SecurityTest]
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.Security)]
public sealed class AllowlistedHandlerAuthDenialMatrixTests : IAsyncLifetime
{
    private const string ScimToken = "allowlist-matrix-scim-bearer-token-0123456789";

    private static readonly (string Method, string Path)[] HandlerAuthedRoutes =
    [
        ("GET", "/scim/v2/Users/"),
        ("POST", "/scim/v2/Users/"),
        ("GET", "/scim/v2/Users/user-1"),
        ("PUT", "/scim/v2/Users/user-1"),
        ("PATCH", "/scim/v2/Users/user-1"),
        ("DELETE", "/scim/v2/Users/user-1"),
        ("GET", "/scim/v2/Groups/"),
        ("POST", "/scim/v2/Groups/"),
        ("GET", "/scim/v2/Groups/group-1"),
        ("PUT", "/scim/v2/Groups/group-1"),
        ("PATCH", "/scim/v2/Groups/group-1"),
        ("DELETE", "/scim/v2/Groups/group-1"),
        ("GET", "/sharing/rest/community/self"),
        ("POST", "/sharing/rest/community/createGroup"),
        ("POST", "/sharing/rest/community/groups/group-1/addUsers"),
        ("POST", "/sharing/rest/community/groups/group-1/removeUsers"),
        ("POST", "/sharing/rest/community/groups/group-1/delete"),
        ("GET", "/api/geoprocessing/jobs/probe/artifacts/0/content"),
        ("GET", "/api/geoprocessing/jobs/probe/custom-artifacts/probe?attempt=1"),
        ("GET", "/api/v1/exports/probe/current.json"),
        ("HEAD", "/api/v1/exports/probe/current.json"),
        ("GET", "/api/v1/exports/probe/v1/collection.json"),
        ("HEAD", "/api/v1/exports/probe/v1/collection.json"),
    ];

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            builder.UseSetting("Licensing:DevGrantEdition", "Enterprise");
            builder.UseSetting("Scim:Enabled", "true");
            builder.UseSetting("Scim:BearerToken", ScimToken);
            builder.UseSetting("Scim:OidcIssuer", "https://idp.example.com");
            builder.UseSetting("Mcp:RequireAuthForDiscovery", "true");
        });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users/")]
    [Endpoint("POST /sharing/rest/community/createGroup")]
    [Endpoint("GET /api/geoprocessing/jobs/{jobId}/artifacts/{artifactIndex}/content")]
    [Endpoint("GET /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    [Endpoint("GET /api/v1/exports/{exportId}/current.json")]
    [Endpoint("HEAD /api/v1/exports/{exportId}/current.json")]
    [Endpoint("GET /api/v1/exports/{exportId}/{version}/{fileName}")]
    [Endpoint("HEAD /api/v1/exports/{exportId}/{version}/{fileName}")]
    public async Task HandlerAuthedAllowlistedRoutes_AnonymousCaller_IsDenied()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        client.DefaultRequestHeaders.Clear();
        var failures = new List<string>();

        foreach (var (method, path) in HandlerAuthedRoutes)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method is "POST" or "PUT" or "PATCH")
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!IsAnonymousDenial(path, response, body))
            {
                failures.Add($"{method} {path} -> {(int)response.StatusCode} {body[..Math.Min(body.Length, 160)]}");
            }
        }

        failures.Should().BeEmpty(
            "every handler-authed allowlisted route must deny anonymous callers ({0} checked):\n{1}",
            HandlerAuthedRoutes.Length,
            string.Join('\n', failures));
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task McpInitialize_WhenRequireAuthForDiscoveryEnabled_AnonymousReturns401()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        client.DefaultRequestHeaders.Clear();
        using var content = new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"probe","version":"1.0"}}}""",
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync("/mcp", content);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /mcp")]
    [Endpoint("DELETE /mcp")]
    public async Task McpStreamAndTerminate_WhenRequireAuthForDiscoveryEnabled_AnonymousReturns401()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        client.DefaultRequestHeaders.Clear();

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, "/mcp");
            using var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /admin/services/{folderName}/{serviceName}.{serviceType}")]
    [Endpoint("GET /rest/admin/{folderName}/{serviceName}.{serviceType}")]
    public async Task GeoServicesAdminServiceResource_UnknownFolder_Returns404()
    {
        using var client = _fixture.CreateClient(allowAutoRedirect: false);
        client.DefaultRequestHeaders.Clear();

        foreach (var path in new[]
        {
            "/admin/services/folder/test.FeatureServer",
            "/rest/admin/folder/test.FeatureServer",
        })
        {
            using var response = await client.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    private static bool IsAnonymousDenial(string path, HttpResponseMessage response, string body)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return true;
        }

        if (response.StatusCode != HttpStatusCode.OK || !path.StartsWith("/sharing/rest/", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.Number
                && code.GetInt32() is 499 or 401 or 403;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

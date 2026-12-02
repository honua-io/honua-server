// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.HealthCheck.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.HealthCheck;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.HealthCheck;

[Protocol(TestProtocols.Health)]
[Collection("Performance")]
public sealed class DeepHealthDiagnosticsIntegrationTests(TestWebApplicationFactory factory)
    : IClassFixture<TestWebApplicationFactory>
{
    private const string AdminPassword = "deep-health-diag-admin-key";

    [IntegrationTest]
    [Operation(Operations.ReadinessCheck)]
    [Endpoint("GET /healthz/deep")]
    public async Task DeepHealthEndpoint_AdminJsonNegotiation_SurfacesReverseProxyMismatchDiagnostics()
    {
        using var host = CreateConfiguredHost();
        using var client = host.CreateClient();

        using var proxyRequest = new HttpRequestMessage(HttpMethod.Get, "/healthz/live");
        proxyRequest.Headers.Add("X-Forwarded-Proto", "https");
        proxyRequest.Headers.Add("X-Forwarded-Host", "maps.customer.example");
        using var liveResponse = await client.SendAsync(proxyRequest);
        liveResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var adminAcceptJson = CreateAdminJsonAcceptRequest("/healthz/deep");
        using var acceptResponse = await client.SendAsync(adminAcceptJson);
        await AssertProxyDegradedJsonAsync(acceptResponse);

        using var adminFormatJson = CreateAdminRequest("/healthz/deep?format=json");
        using var formatResponse = await client.SendAsync(adminFormatJson);
        await AssertProxyDegradedJsonAsync(formatResponse);
    }

    [IntegrationTest]
    [Operation(Operations.ReadinessCheck)]
    [Endpoint("GET /healthz/deep")]
    public async Task DeepHealthEndpoint_AnonymousCallers_PreservePlainProbeAndDenyExplicitJsonFormat()
    {
        using var host = CreateConfiguredHost();
        using var client = host.CreateClient();

        using var acceptJsonRequest = new HttpRequestMessage(HttpMethod.Get, "/healthz/deep");
        acceptJsonRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var acceptResponse = await client.SendAsync(acceptJsonRequest);

        acceptResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        acceptResponse.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
        (await acceptResponse.Content.ReadAsStringAsync()).Should().Be("Ready");

        using var explicitFormatResponse = await client.GetAsync("/healthz/deep?format=json");
        explicitFormatResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private WebApplicationFactory<Program> CreateConfiguredHost()
    {
        var checker = Substitute.For<IDatabaseHealthChecker>();
        checker.IsDatabaseHealthyAsync(Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Substitute.For<IMetadataV2GraphProvider>();
        catalog.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(
            new MetadataV2GraphSnapshot(new MetadataV2Graph(), "empty", DateTimeOffset.UtcNow));

        return factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            builder.UseSetting("ForwardedHeaders:Enabled", "false");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(checker);
                services.AddSingleton(catalog);
            });
        });
    }

    private static HttpRequestMessage CreateAdminRequest(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-API-Key", AdminPassword);
        return request;
    }

    private static HttpRequestMessage CreateAdminJsonAcceptRequest(string path)
    {
        var request = CreateAdminRequest(path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static async Task AssertProxyDegradedJsonAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        response.Headers.CacheControl?.NoStore.Should().BeTrue();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("status").GetString().Should().Be("ready");
        var proxyCheck = root.GetProperty("checks").GetProperty(ReverseProxyUrlHealthCheck.CheckName);
        proxyCheck.GetProperty("status").GetString().Should().Be("Degraded");
        proxyCheck.GetProperty("data").GetProperty("mismatch_detected").GetBoolean().Should().BeTrue();
        proxyCheck.GetProperty("data").GetProperty("remediation_hint").GetString()
            .Should().Contain("ForwardedHeaders__Enabled=true")
            .And.Contain("PUBLIC_BASE_URL");
    }
}

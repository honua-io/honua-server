// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Server.Features.Admin.LayerUsage;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class LayerUsageEndpointsTests
{
    private const string AdminPassword = "layer-usage-test-admin-key";
    private const string RollupPath = "/api/v1/admin/usage/layers";
    private const string ExportPath = "/api/v1/admin/usage/layers/export";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/usage/layers")]
    public async Task GetRollup_AsPlatformAdmin_ReturnsServiceScopedCounts()
    {
        await using var fixture = await StartAsync();
        await SeedUsageAsync(fixture);
        using var admin = CreateAdminClient(fixture);

        using var response = await admin.GetAsync(RollupPath);

        response.Be200Ok();
        var body = await response.Content.ReadAsStringAsync();
        var rollup = JsonSerializer.Deserialize(body, LayerUsageJsonContext.Default.LayerUsageRollupResponse);
        rollup.Should().NotBeNull();
        rollup!.TotalSampledRequests.Should().Be(2);
        rollup.Layers.Select(static l => (l.Service, l.LayerId, l.RequestCount))
            .Should().Equal(("svc-a", "0", 1L), ("svc-b", "0", 1L));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/usage/layers")]
    public async Task GetRollup_WithInvalidSince_ReturnsBadRequest()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);

        using var response = await admin.GetAsync($"{RollupPath}?since=not-a-timestamp");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/usage/layers/export")]
    public async Task GetExport_AsPlatformAdmin_StreamsNdjsonWithNoSniff()
    {
        await using var fixture = await StartAsync();
        await SeedUsageAsync(fixture);
        using var admin = CreateAdminClient(fixture);

        using var response = await admin.GetAsync(ExportPath);

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/x-ndjson");
        response.Headers.TryGetValues("X-Content-Type-Options", out var values).Should().BeTrue();
        values.Should().Contain("nosniff");
        var lines = (await response.Content.ReadAsStringAsync())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Should().HaveCount(2);
        var first = JsonSerializer.Deserialize(lines[0], LayerUsageJsonContext.Default.LayerUsageRecord);
        first!.Service.Should().Be("svc-a");
    }

    [IntegrationTheory]
    [InlineData(RollupPath)]
    [InlineData(ExportPath)]
    [Endpoint("GET /api/v1/admin/usage/layers")]
    [Endpoint("GET /api/v1/admin/usage/layers/export")]
    public async Task Get_WithoutAdministratorCredentials_IsRefused(string path)
    {
        await using var fixture = await StartAsync();
        using var anonymous = fixture.CreateClient();

        using var response = await anonymous.GetAsync(path);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    private static async Task<WebAppFixture> StartAsync()
    {
        var fixture = new WebAppFixture().UsePrivateDatabase().ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            builder.UseSetting("Observability:LayerUsage:Enabled", "true");
            builder.UseSetting("Observability:LayerUsage:SampleRate", "1.0");
        });
        await fixture.InitializeAsync();
        return fixture;
    }

    private static async Task SeedUsageAsync(WebAppFixture fixture)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ILayerUsageStore>();
        var now = DateTimeOffset.UtcNow;
        await store.AppendAsync(
        [
            Sample(now.AddMinutes(-2), "svc-a"),
            Sample(now.AddMinutes(-1), "svc-b"),
        ]);
    }

    private static LayerUsageRecord Sample(DateTimeOffset timestamp, string service) => new()
    {
        Timestamp = timestamp,
        Protocol = "geoservices",
        Operation = "query",
        Service = service,
        LayerIds = ["0"],
        CallerId = $"key-{service}",
        StatusCode = StatusCodes.Status200OK,
        Bytes = 64,
        DurationMs = 5.0
    };

    private static HttpClient CreateAdminClient(WebAppFixture fixture)
        => fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
}

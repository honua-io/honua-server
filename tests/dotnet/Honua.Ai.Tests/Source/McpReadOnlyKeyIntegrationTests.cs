// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Discovery;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed class McpReadOnlyKeyFixture : IAsyncLifetime
{
    // The test host adds its catalog after the production composition gate for this tool has run.
    internal WebAppFixture App { get; } = new WebAppFixture().ConfigureServices(services =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ResolveEntityTool>())).ConfigureWebHost(builder =>
    {
        builder.UseSetting("HONUA_DEV_AUTH", "false");
        builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
        builder.UseSetting("Licensing:DevGrantEdition", "Pro");
    });

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.GetMetadata)]
public sealed class McpReadOnlyKeyIntegrationTests(McpReadOnlyKeyFixture fixture) : IClassFixture<McpReadOnlyKeyFixture>
{
    private const string ProcessCatalogUri = "honua://catalog/processes";
    private const string FeatureCatalogUri = "honua://catalog/features";
    private static readonly string[] RecommendedReadOnlyGrants = ["agent", "admin:read", "read:*"];
    private static readonly object ResolveTestService = new { text = WebAppFixture.TestServiceId, entityType = "service" };
    private static readonly object GroundingGoal = new { goal = "buffer the test layer by 100 meters" };
    private static readonly object ClarifiedGoal = new
    {
        intentId = "intent-read-only",
        goal = "buffer the test layer by 100 meters",
        response = new { intentId = "intent-read-only", answers = new Dictionary<string, string[]> { ["workflow_family"] = ["Analyze"] } },
    };

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task ListCapabilities_RecommendedReadOnlyKey_ReturnsTheCatalog()
    {
        var result = await CallAsRecommendedKeyAsync("honua_list_capabilities", new { });
        result.GetProperty("totalToolCount").GetInt32().Should().BePositive();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task ResolveEntity_RecommendedReadOnlyKey_FindsAReadableService()
    {
        var result = await CallAsRecommendedKeyAsync("honua_resolve_entity", ResolveTestService);
        ServiceNames(result).Should().Contain(WebAppFixture.TestServiceId);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task GroundCandidates_RecommendedReadOnlyKey_RanksReadableDatasets()
    {
        var result = await CallAsRecommendedKeyAsync("honua_ground_candidates", GroundingGoal);
        Candidates(result, "datasets").Should().NotBeEmpty(result.GetRawText());
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task ClarifyIntent_RecommendedReadOnlyKey_ContinuesGrounding()
    {
        var result = await CallAsRecommendedKeyAsync("honua_clarify_intent", ClarifiedGoal);
        Candidates(result, "datasets").Should().NotBeEmpty(result.GetRawText());
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task ProcessCatalog_RecommendedReadOnlyKey_IsReadable()
    {
        using var client = await CreateKeyClientAsync(RecommendedReadOnlyGrants);
        (await ReadResourceAsync(client, ProcessCatalogUri)).TryGetProperty("result", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task FeatureCatalog_RecommendedReadOnlyKey_IsReadable()
    {
        using var client = await CreateKeyClientAsync(RecommendedReadOnlyGrants);
        (await ReadResourceAsync(client, FeatureCatalogUri)).TryGetProperty("result", out _).Should().BeTrue();
    }

    [IntegrationTheory]
    [InlineData("read:*")]
    [InlineData("read:test")]
    [Endpoint("POST /mcp")]
    public async Task Discovery_KeyWithOnlyACoveringReadGrant_FindsTheService(string readGrant)
    {
        var (services, datasets) = await DiscoverTestServiceAsync(readGrant);
        services.Should().Contain(WebAppFixture.TestServiceId);
        datasets.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task Discovery_KeyWithOnlyAnotherServicesReadGrant_FindsNothing()
    {
        var (services, datasets) = await DiscoverTestServiceAsync("read:another-service");
        services.Should().BeEmpty();
        datasets.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task Discovery_KeyWithoutAReadGrant_IsRefused()
    {
        using var client = await CreateKeyClientAsync("agent", "ops:read");

        JsonElement[] answers =
        [
            await CallToolAsync(client, "honua_list_capabilities", new { }),
            await CallToolAsync(client, "honua_resolve_entity", ResolveTestService),
            await CallToolAsync(client, "honua_ground_candidates", GroundingGoal),
            await CallToolAsync(client, "honua_clarify_intent", ClarifiedGoal),
            await ReadResourceAsync(client, ProcessCatalogUri),
            await ReadResourceAsync(client, FeatureCatalogUri),
        ];

        answers.Should().AllSatisfy(answer => answer.GetRawText().Should().Contain("permission_denied"));
    }

    [IntegrationTheory]
    [InlineData("admin:read")]
    [InlineData("read:*")]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{proposalId}/approve")]
    public async Task ReadOnlyKey_WritePublishAndApprove_AreRefused(string grant)
    {
        using var client = await CreateKeyClientAsync("agent", "read:*", grant);

        var publish = await CallToolAsync(client, "honua_admin_layer_publish", new
        {
            connectionId = Guid.NewGuid(),
            schema = "public",
            table = "parcels",
            layerName = "parcels",
        });
        var write = await CallToolAsync(client, "honua_admin_layer_display_set",
            new { storageLayerId = WebAppFixture.TestLayerId, displayField = "name" });
        using var approval = await client.PostAsync($"/api/v1/admin/proposals/{Guid.NewGuid()}/approve", content: null);

        publish.GetRawText().Should().Contain("permission_denied");
        write.GetRawText().Should().Contain("permission_denied");
        approval.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<JsonElement> CallAsRecommendedKeyAsync(string tool, object arguments)
    {
        using var client = await CreateKeyClientAsync(RecommendedReadOnlyGrants);
        return Succeeded(await CallToolAsync(client, tool, arguments));
    }

    private async Task<HttpClient> CreateKeyClientAsync(params string[] grants)
    {
        var keys = fixture.App.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await keys.CreateAsync($"read-only-{Guid.NewGuid():N}", grants,
            DateTimeOffset.UtcNow.AddMinutes(30), "read-only-key-test", CancellationToken.None);
        return fixture.App.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", created.Key));
    }

    private static JsonElement Succeeded(JsonElement answer)
    {
        answer.TryGetProperty("result", out var result).Should().BeTrue(answer.GetRawText());
        result.GetProperty("isError").GetBoolean().Should().BeFalse(answer.GetRawText());
        return result.GetProperty("structuredContent");
    }

    private async Task<(string?[] Services, JsonElement[] Datasets)> DiscoverTestServiceAsync(string readGrant)
    {
        using var client = await CreateKeyClientAsync("agent", readGrant);
        var resolved = Succeeded(await CallToolAsync(client, "honua_resolve_entity", ResolveTestService));
        var grounded = Succeeded(await CallToolAsync(client, "honua_ground_candidates", GroundingGoal));
        return (ServiceNames(resolved), Candidates(grounded, "datasets"));
    }

    private static string?[] ServiceNames(JsonElement resolved) =>
        resolved.GetProperty("matches").EnumerateArray().Select(match => match.GetProperty("serviceName").GetString()).ToArray();

    private static JsonElement[] Candidates(JsonElement grounded, string kind) =>
        grounded.GetProperty("candidates").GetProperty(kind).EnumerateArray().ToArray();

    private static Task<JsonElement> CallToolAsync(HttpClient client, string name, object arguments) =>
        SendAsync(client, "tools/call", new { name, arguments });

    private static Task<JsonElement> ReadResourceAsync(HttpClient client, string uri) =>
        SendAsync(client, "resources/read", new { uri });

    private static async Task<JsonElement> SendAsync(HttpClient client, string method, object parameters)
    {
        using var response = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }
}

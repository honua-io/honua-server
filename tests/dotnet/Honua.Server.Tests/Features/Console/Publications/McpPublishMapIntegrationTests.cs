// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Console.Publications;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
public sealed class McpPublishMapIntegrationTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture;
    private HttpClient _agentClient = null!;
    private HttpClient _anonymousClient = null!;

    public McpPublishMapIntegrationTests()
    {
        _fixture = new WebAppFixture()
            .WithProductionJobSubstrate()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("Public:BaseUrl", "http://localhost");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IContentPublicationStore>();
                services.AddSingleton<IContentPublicationStore, InMemoryContentPublicationStore>();
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _agentClient = await HumanApprovedOperation.CreateAgentClientAsync(_fixture);
        _anonymousClient = _fixture.CreateClient();
    }

    public Task DisposeAsync()
    {
        _agentClient.Dispose();
        _anonymousClient.Dispose();
        return _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task ToolsCall_PublishMap_AgentProposalApprovedByHuman_PublishesAndServesRoute()
    {
        var slug = $"mcp-approved-{Guid.NewGuid():N}";
        var proposalId = await ProposePublishMapAsync(_agentClient, new
        {
            title = "Watershed Risk Map",
            routeSlug = slug,
            visibility = "public",
            contentPayload = new { version = 8, sources = new { }, layers = Array.Empty<object>() },
        });

        using var beforeApproval = await _anonymousClient.GetAsync($"/api/v1/published/{slug}");
        beforeApproval.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var approvalStatus = await HumanApprovedOperation.ApproveAsync(_fixture, proposalId);
        approvalStatus.Should().Be("Succeeded");

        using var published = await _anonymousClient.GetAsync($"/api/v1/published/{slug}");
        published.StatusCode.Should().Be(HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        var view = await published.Content.ReadFromJsonAsync(ContentPublicationJsonContext.Default.PublishedArtifactView);
        view.Should().NotBeNull();
        view!.RouteSlug.Should().Be(slug);
        view.Title.Should().Be("Watershed Risk Map");
        view.Kind.Should().Be(ContentPublicationKind.Map);
        view.Visibility.Should().Be(ContentPublicationVisibility.Public);
        view.Revision.Should().Be(1);
        await AssertServesMapDocumentAsync(published);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ToolsCall_PublishMap_ArgumentsWithACredential_ShowsEveryOtherArgument()
    {
        var proposalId = await ProposePublishMapAsync(_agentClient, new
        {
            title = "Watershed Risk Map",
            routeSlug = $"mcp-shown-{Guid.NewGuid():N}",
            contentPayload = new
            {
                version = 8,
                name = "Watershed",
                sources = new { rivers = new { type = "raster", tiles = new[] { "https://tiles.example/{z}/{x}/{y}.png?token=c2VjcmV0" } } },
                layers = Array.Empty<object>(),
            },
            visibility = "public",
        });
        using var human = await EmulatedHumanApprovalSession.CreateClientAsync(_fixture.Services, () => _fixture.CreateClient());

        var answer = await human.GetStringAsync($"/api/v1/admin/proposals/{proposalId}");
        using var review = await human.GetAsync($"/api/v1/admin/proposals/{proposalId}/approval-review");
        var approval = await ApproveAsync(human, proposalId);

        answer.Should().NotContain("c2VjcmV0");
        (await review.Content.ReadAsStringAsync()).Should().Contain("[REDACTED]").And.NotContain("c2VjcmV0");
        var proposal = JsonSerializer.Deserialize<JsonElement>(answer);
        proposal.GetProperty("summary").GetString().Should().Contain("with visibility \"public\"");
        var payload = JsonSerializer.Deserialize<JsonElement>(proposal.GetProperty("executionPayload").GetString()!);
        payload.GetProperty("arguments").GetString().Should().Contain("\"visibility\":\"public\"")
            .And.Contain("{y}.png?token=[REDACTED]");
        proposal.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString())
            .Should().Contain("1 credential value is replaced with [REDACTED].");
        approval.GetProperty("status").GetString().Should().Be("Succeeded");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task ToolsCall_PublishMap_PrivateVisibility_AllowsApprovingOwnerAndRefusesOthers()
    {
        var slug = $"mcp-private-{Guid.NewGuid():N}";
        var proposalId = await ProposePublishMapAsync(_agentClient, new
        {
            title = "Private Operations Map",
            routeSlug = slug,
            contentPayload = new { version = 8, sources = new { }, layers = Array.Empty<object>() },
        });

        using var human = await EmulatedHumanApprovalSession.CreateClientAsync(
            _fixture.Services,
            () => _fixture.CreateClient());
        var approval = await ApproveAsync(human, proposalId);
        approval.GetProperty("status").GetString().Should().Be("Succeeded");

        var routePath = $"/api/v1/published/{slug}";
        using var ownerRead = await human.GetAsync(routePath);
        ownerRead.StatusCode.Should().Be(HttpStatusCode.OK, await ownerRead.Content.ReadAsStringAsync());
        await AssertServesMapDocumentAsync(ownerRead);

        using var otherCallerRead = await _agentClient.GetAsync(routePath);
        otherCallerRead.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var anonymousRead = await _anonymousClient.GetAsync(routePath);
        anonymousRead.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ToolsCall_PublishMap_MissingPublishedServiceDependency_IsRefusedBeforeAnyoneIsAsked()
    {
        var result = await CallPublishMapAsync(_agentClient, new
        {
            title = "Broken Dependency Map",
            routeSlug = $"mcp-broken-dep-{Guid.NewGuid():N}",
            dependencies = new[] { new { kind = "published-service", refId = "nonexistent-service" } },
        });

        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var refusal = result.GetProperty("structuredContent");
        refusal.GetProperty("code").GetString().Should().Be("failed_precondition");
        refusal.GetProperty("message").GetString().Should().Contain("nonexistent-service");
        refusal.TryGetProperty("proposalId", out _).Should().BeFalse();
    }

    private static async Task AssertServesMapDocumentAsync(HttpResponseMessage published)
    {
        using var view = JsonDocument.Parse(await published.Content.ReadAsStringAsync());
        view.RootElement.TryGetProperty("contentPayload", out var payload).Should().BeTrue("the route must serve the published map document");
        using var map = JsonDocument.Parse(payload.GetString()!);
        map.RootElement.GetProperty("version").GetInt32().Should().Be(8);
        map.RootElement.GetProperty("layers").GetArrayLength().Should().Be(0);
    }

    private static async Task<string> ProposePublishMapAsync(HttpClient client, object arguments)
    {
        var result = await CallPublishMapAsync(client, arguments);
        var body = result.GetRawText();
        (result.TryGetProperty("isError", out var flag) && flag.ValueKind == JsonValueKind.True).Should().BeFalse(body);
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("status").GetString().Should().Be("AwaitingApproval", body);
        var proposalId = structured.GetProperty("proposalId").GetString();
        proposalId.Should().NotBeNullOrWhiteSpace(body);
        return proposalId!;
    }

    private static async Task<JsonElement> CallPublishMapAsync(HttpClient client, object arguments)
    {
        using var response = await client.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "honua_publish_map", arguments },
        });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        return document.RootElement.GetProperty("result").Clone();
    }

    private static async Task<JsonElement> ApproveAsync(HttpClient human, string proposalId)
    {
        using var review = await human.GetAsync($"/api/v1/admin/proposals/{proposalId}/approval-review");
        var reviewBody = await review.Content.ReadAsStringAsync();
        review.IsSuccessStatusCode.Should().BeTrue(reviewBody);
        using var snapshot = JsonDocument.Parse(reviewBody);
        var capability = snapshot.RootElement.GetProperty("review").GetProperty("capability").GetString();
        using var decision = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/proposals/{proposalId}/approve");
        decision.Headers.Add("X-Honua-Approval-Capability", capability);
        using var approved = await human.SendAsync(decision);
        var approvedBody = await approved.Content.ReadAsStringAsync();
        approved.IsSuccessStatusCode.Should().BeTrue(approvedBody);
        using var payload = JsonDocument.Parse(approvedBody);
        return payload.RootElement.Clone();
    }
}

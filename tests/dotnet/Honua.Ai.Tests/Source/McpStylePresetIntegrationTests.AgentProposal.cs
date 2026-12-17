// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Styling;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpStylePresetIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task AgentKeyStyleProposal_LayerStyleChangedBeforeApproval_IsRejectedAndRequiresReproposal()
    {
        var agentKey = await CreateScopedAgentKeyAsync("ai-agent-stale", ["agent", "read:*", "admin:write"]);
        using var admin = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedTestLayerStyleAsync(admin);

        using var scope = _fixture.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var (competingStyleId, proposedStyleId) = await SeedCompetingStylesAsync(catalog);

        using var agentClient = _fixture.CreateClient();
        agentClient.DefaultRequestHeaders.Add("X-API-Key", agentKey);
        var session = await InitializeMcpSessionAsync(agentClient);
        var proposal = await ProposePresetAsync(agentClient, session, proposedStyleId);
        var proposalId = proposal.GetProperty("proposalId").GetString()!;

        (await catalog.AssociatePrimaryLayerAsync(WebAppFixture.TestLayerId, competingStyleId)).Should().NotBeNull();

        using var detailResponse = await agentClient.GetAsync($"/api/v1/admin/proposals/{proposalId}");
        detailResponse.IsSuccessStatusCode.Should().BeTrue(await detailResponse.Content.ReadAsStringAsync());
        using var detailDoc = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        detailDoc.RootElement.GetProperty("status").GetString().Should().Be("Rejected");
        detailDoc.RootElement.GetProperty("requiresReproposal").GetBoolean().Should().BeTrue();
        detailDoc.RootElement.GetProperty("approvalRemediation").GetString().Should().Contain("fresh proposal");
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(competingStyleId);
    }

    private async Task<string> CreateScopedAgentKeyAsync(string prefix, string[] permissions)
    {
        var keys = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await keys.CreateAsync(
            $"{prefix}-{Guid.NewGuid():N}", permissions, DateTimeOffset.UtcNow.AddMinutes(30),
            "issue-10970-test", CancellationToken.None);
        return created.Key;
    }

    private static async Task<(string CompetingStyleId, string ProposedStyleId)> SeedCompetingStylesAsync(IStyleCatalog catalog)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var initialStyleId = $"stale-initial-{suffix}";
        var competingStyleId = $"stale-competing-{suffix}";
        var proposedStyleId = $"stale-proposed-{suffix}";
        (await catalog.CreateStyleAsync(initialStyleId, CircleStyle("#0000ff"), title: "Initial")).Should().NotBeNull();
        (await catalog.CreateStyleAsync(competingStyleId, CircleStyle("#00aa00"), title: "Competing")).Should().NotBeNull();
        (await catalog.CreateStyleAsync(proposedStyleId, CircleStyle("#ef2020"), title: "Proposed")).Should().NotBeNull();
        (await catalog.AssociatePrimaryLayerAsync(WebAppFixture.TestLayerId, initialStyleId)).Should().NotBeNull();
        return (competingStyleId, proposedStyleId);
    }
}

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
public sealed class McpStylePresetAgentProposalIntegrationTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithProductionJobSubstrate().ConfigureServices(services =>
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ApplyStylePresetTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, GetStyleTool>());
    }).ConfigureWebHost(builder =>
    {
        builder.UseSetting("HONUA_DEV_AUTH", "false");
        builder.UseSetting("Public:BaseUrl", "http://localhost");
        builder.UseSetting("Licensing:DevGrantEdition", "Pro");
    });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task AgentKeyWithAdminWritePreset_DryRunIsReadOnly_ProposesWithBeforeAfterDiff_CannotSelfApprove_AndAppliesAfterHumanApproval()
    {
        var agentPresetKey = await CreateKeyAsync("ai-agent-preset", ["agent", "read:*", "admin:write"]);
        var agentApproveKey = await CreateKeyAsync("ai-agent-approve", ["agent", "read:*", "admin:write", "admin:approve"]);

        using var admin = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedLayerStyleAsync(admin);

        using var scope = _fixture.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var (beforeStyleId, afterStyleId) = await SeedBeforeAndAfterStylesAsync(catalog);

        using var agentClient = CreateApiKeyClient(agentPresetKey);
        var session = await InitializeSessionAsync(agentClient);

        await AssertDryRunLeavesStyleUnchangedAsync(agentClient, session, afterStyleId);
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(beforeStyleId);

        var proposalId = await SubmitAgentProposalAsync(agentClient, session, afterStyleId);
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(beforeStyleId);

        await AssertProposalDiffAsync(agentClient, proposalId, (beforeStyleId, afterStyleId));
        using var approverKeyClient = CreateApiKeyClient(agentApproveKey);
        await AssertAgentsCannotApproveAsync(proposalId, [agentClient, approverKeyClient]);
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(beforeStyleId);

        var applied = await HumanApprovedOperation.ApproveAndReadHandleAsync(_fixture, proposalId);
        applied.GetProperty("status").GetString().Should().Be("Completed");
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(afterStyleId);
    }

    private async Task<string> CreateKeyAsync(string prefix, string[] permissions)
    {
        var keys = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await keys.CreateAsync(
            $"{prefix}-{Guid.NewGuid():N}", permissions, DateTimeOffset.UtcNow.AddMinutes(30),
            "issue-10970-test", CancellationToken.None);
        return created.Key;
    }

    private static async Task<(string BeforeStyleId, string AfterStyleId)> SeedBeforeAndAfterStylesAsync(IStyleCatalog catalog)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var beforeStyleId = $"agent-before-{suffix}";
        var afterStyleId = $"agent-after-{suffix}";
        (await catalog.CreateStyleAsync(beforeStyleId, CircleStyle("#0000ff"), title: "Before Blue")).Should().NotBeNull();
        (await catalog.CreateStyleAsync(afterStyleId, CircleStyle("#ef2020"), title: "After Red")).Should().NotBeNull();
        (await catalog.AssociatePrimaryLayerAsync(WebAppFixture.TestLayerId, beforeStyleId)).Should().NotBeNull();
        return (beforeStyleId, afterStyleId);
    }

    private static async Task AssertDryRunLeavesStyleUnchangedAsync(HttpClient agentClient, string session, string afterStyleId)
    {
        var dryRun = await CallToolAsync(agentClient, session, $$"""
            {"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":{{WebAppFixture.TestLayerId}},"styleId":"{{afterStyleId}}","dryRun":true}
            """);
        dryRun.GetProperty("isError").GetBoolean().Should().BeFalse(dryRun.ToString());
        var dryRunContent = dryRun.GetProperty("structuredContent");
        dryRunContent.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        dryRunContent.GetProperty("applied").GetBoolean().Should().BeFalse();
    }

    private static async Task<string> SubmitAgentProposalAsync(HttpClient agentClient, string session, string afterStyleId)
    {
        var proposalResult = await CallToolAsync(agentClient, session, $$"""
            {"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":{{WebAppFixture.TestLayerId}},"styleId":"{{afterStyleId}}"}
            """);
        proposalResult.GetProperty("isError").GetBoolean().Should().BeTrue(proposalResult.ToString());
        var proposalContent = proposalResult.GetProperty("structuredContent");
        proposalContent.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        var proposalId = proposalContent.GetProperty("proposalId").GetString()!;
        proposalId.Should().NotBeNullOrWhiteSpace();
        return proposalId;
    }

    private static async Task AssertProposalDiffAsync(
        HttpClient agentClient, string proposalId, (string Before, string After) styles)
    {
        using var detailResponse = await agentClient.GetAsync($"/api/v1/admin/proposals/{proposalId}");
        detailResponse.IsSuccessStatusCode.Should().BeTrue(await detailResponse.Content.ReadAsStringAsync());
        using var detailDoc = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        var diffText = string.Join("\n", detailDoc.RootElement.GetProperty("diff").EnumerateArray().Select(line => line.GetString()));
        diffText.Should().Contain(styles.Before).And.Contain("Before Blue").And.Contain("#0000ff");
        diffText.Should().Contain(styles.After).And.Contain("After Red").And.Contain("#ef2020");
        detailDoc.RootElement.GetProperty("requiresReproposal").GetBoolean().Should().BeFalse();
    }

    private static async Task AssertAgentsCannotApproveAsync(string proposalId, HttpClient[] keyClients)
    {
        foreach (var keyClient in keyClients)
        {
            using var reviewAttempt = await keyClient.GetAsync($"/api/v1/admin/proposals/{proposalId}/approval-review");
            reviewAttempt.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var approveAttempt = await keyClient.PostAsync($"/api/v1/admin/proposals/{proposalId}/approve", content: null);
            approveAttempt.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    private HttpClient CreateApiKeyClient(string apiKey)
    {
        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        return client;
    }

    private static async Task<string> InitializeSessionAsync(HttpClient client)
    {
        using var content = new StringContent("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
              "protocolVersion":"2025-03-26","capabilities":{},
              "clientInfo":{"name":"agent-style-test","version":"1.0"}}}
            """, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/mcp", content);
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("Mcp-Session-Id").Single();
    }

    private static async Task<JsonElement> CallToolAsync(HttpClient client, string session, string argumentsJson)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent($$$"""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"honua_apply_style_preset","arguments":{{{argumentsJson}}}}}
                """, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Mcp-Session-Id", session);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(document.RootElement.ToString());
        return document.RootElement.GetProperty("result").Clone();
    }

    private static async Task SeedLayerStyleAsync(HttpClient adminClient)
    {
        var layer = new StyleLayerDescriptor(WebAppFixture.TestLayerId, "Test Layer", MetadataV2GeometryType.Point);
        var styleJson = JsonSerializer.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        var request = new LayerStyleUpdateRequest { MapLibreStyle = JsonSerializer.Deserialize<JsonElement>(styleJson) };
        using var content = JsonContent.Create(request, LayerStyleJsonContext.Default.LayerStyleUpdateRequest);
        using var response = await adminClient.PutAsync($"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/style", content);
        response.Be200Ok();
    }

    private static string CircleStyle(string hexColor) => $$$"""
        {"version":8,"sources":{},"layers":[{"id":"points","type":"circle","source":"features",
          "paint":{"circle-radius":8,"circle-color":"{{{hexColor}}}","circle-opacity":1,"circle-stroke-width":0}}]}
        """;
}

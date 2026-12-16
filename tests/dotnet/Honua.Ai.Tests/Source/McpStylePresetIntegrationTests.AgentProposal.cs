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
        var keys = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var agentPreset = await keys.CreateAsync(
            $"ai-agent-stale-{Guid.NewGuid():N}",
            ["agent", "read:*", "admin:write"],
            DateTimeOffset.UtcNow.AddMinutes(30),
            "issue-10970-test",
            CancellationToken.None);

        using var admin = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedTestLayerStyleAsync(admin);

        using var scope = _fixture.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var suffix = Guid.NewGuid().ToString("N");
        var initialStyleId = $"stale-initial-{suffix}";
        var competingStyleId = $"stale-competing-{suffix}";
        var proposedStyleId = $"stale-proposed-{suffix}";
        (await catalog.CreateStyleAsync(initialStyleId, CircleStyle("#0000ff"), title: "Initial")).Should().NotBeNull();
        (await catalog.CreateStyleAsync(competingStyleId, CircleStyle("#00aa00"), title: "Competing")).Should().NotBeNull();
        (await catalog.CreateStyleAsync(proposedStyleId, CircleStyle("#ef2020"), title: "Proposed")).Should().NotBeNull();
        (await catalog.AssociatePrimaryLayerAsync(WebAppFixture.TestLayerId, initialStyleId)).Should().NotBeNull();

        using var agentClient = _fixture.CreateClient();
        agentClient.DefaultRequestHeaders.Add("X-API-Key", agentPreset.Key);
        var session = await InitializeMcpSessionAsync(agentClient);
        var proposal = await ProposePresetAsync(agentClient, session, proposedStyleId);
        var proposalId = proposal.GetProperty("proposalId").GetString()!;

        // Someone else changes the target layer's style before approval.
        (await catalog.AssociatePrimaryLayerAsync(WebAppFixture.TestLayerId, competingStyleId)).Should().NotBeNull();

        // Reading the proposal settles it as Rejected and signals requiresReproposal.
        using var detailResponse = await agentClient.GetAsync($"/api/v1/admin/proposals/{proposalId}");
        detailResponse.IsSuccessStatusCode.Should().BeTrue(await detailResponse.Content.ReadAsStringAsync());
        using var detailDoc = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        detailDoc.RootElement.GetProperty("status").GetString().Should().Be("Rejected");
        detailDoc.RootElement.GetProperty("requiresReproposal").GetBoolean().Should().BeTrue();
        detailDoc.RootElement.GetProperty("approvalRemediation").GetString().Should().Contain("fresh proposal");

        // The competing style was NOT overwritten.
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(competingStyleId);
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
        var keys = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var agentPreset = await keys.CreateAsync(
            $"ai-agent-preset-{Guid.NewGuid():N}",
            ["agent", "read:*", "admin:write"],
            DateTimeOffset.UtcNow.AddMinutes(30),
            "issue-10970-test",
            CancellationToken.None);
        var agentWithApprove = await keys.CreateAsync(
            $"ai-agent-approve-{Guid.NewGuid():N}",
            ["agent", "read:*", "admin:write", "admin:approve"],
            DateTimeOffset.UtcNow.AddMinutes(30),
            "issue-10970-test",
            CancellationToken.None);

        using var admin = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedLayerStyleAsync(admin);

        using var scope = _fixture.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var suffix = Guid.NewGuid().ToString("N");
        var beforeStyleId = $"agent-before-{suffix}";
        var afterStyleId = $"agent-after-{suffix}";
        (await catalog.CreateStyleAsync(beforeStyleId, CircleStyle("#0000ff"), title: "Before Blue")).Should().NotBeNull();
        (await catalog.CreateStyleAsync(afterStyleId, CircleStyle("#ef2020"), title: "After Red")).Should().NotBeNull();
        (await catalog.AssociatePrimaryLayerAsync(WebAppFixture.TestLayerId, beforeStyleId)).Should().NotBeNull();

        using var agentClient = CreateApiKeyClient(agentPreset.Key);
        var session = await InitializeSessionAsync(agentClient);

        // Dry run stays read-only under the default agent approval policy.
        var dryRun = await CallToolAsync(agentClient, session, $$"""
            {"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":{{WebAppFixture.TestLayerId}},"styleId":"{{afterStyleId}}","dryRun":true}
            """);
        dryRun.GetProperty("isError").GetBoolean().Should().BeFalse(dryRun.ToString());
        var dryRunContent = dryRun.GetProperty("structuredContent");
        dryRunContent.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        dryRunContent.GetProperty("applied").GetBoolean().Should().BeFalse();
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(beforeStyleId);

        // Non-dry-run files a proposal for human approval without mutating the layer.
        var proposalResult = await CallToolAsync(agentClient, session, $$"""
            {"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":{{WebAppFixture.TestLayerId}},"styleId":"{{afterStyleId}}"}
            """);
        proposalResult.GetProperty("isError").GetBoolean().Should().BeTrue(proposalResult.ToString());
        var proposalContent = proposalResult.GetProperty("structuredContent");
        proposalContent.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        var proposalId = proposalContent.GetProperty("proposalId").GetString()!;
        proposalId.Should().NotBeNullOrWhiteSpace();
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(beforeStyleId);

        // Proposal detail surfaces the before/after style diff to the human approver.
        using var detailResponse = await agentClient.GetAsync($"/api/v1/admin/proposals/{proposalId}");
        detailResponse.IsSuccessStatusCode.Should().BeTrue(await detailResponse.Content.ReadAsStringAsync());
        using var detailDoc = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        var diffText = string.Join("\n", detailDoc.RootElement.GetProperty("diff").EnumerateArray().Select(line => line.GetString()));
        diffText.Should().Contain(beforeStyleId).And.Contain("Before Blue").And.Contain("#0000ff");
        diffText.Should().Contain(afterStyleId).And.Contain("After Red").And.Contain("#ef2020");
        detailDoc.RootElement.GetProperty("requiresReproposal").GetBoolean().Should().BeFalse();

        // Neither the proposing agent key nor an agent key with admin:approve can approve the proposal.
        using var approverKeyClient = CreateApiKeyClient(agentWithApprove.Key);
        foreach (var keyClient in new[] { agentClient, approverKeyClient })
        {
            using var reviewAttempt = await keyClient.GetAsync($"/api/v1/admin/proposals/{proposalId}/approval-review");
            reviewAttempt.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var approveAttempt = await keyClient.PostAsync($"/api/v1/admin/proposals/{proposalId}/approve", content: null);
            approveAttempt.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(beforeStyleId);

        // Only after a human approves in an interactive session does the pinned style apply.
        var applied = await HumanApprovedOperation.ApproveAndReadHandleAsync(_fixture, proposalId);
        applied.GetProperty("status").GetString().Should().Be("Completed");
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))[0].StyleId.Should().Be(afterStyleId);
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

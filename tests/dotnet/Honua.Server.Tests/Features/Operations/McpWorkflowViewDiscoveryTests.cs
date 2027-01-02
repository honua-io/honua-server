// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.OperationsToolset;

// An agent connected to /mcp without a view finds the tools of the other views from the server's answers alone.
[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.Query)]
public sealed class McpWorkflowViewDiscoveryTests : IAsyncLifetime
{
    private const string Tool = "honua_diagnose_job";
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestAuthorization();
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await ConnectAsync(_fixture, "*", "agent");
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task ListCapabilities_WithoutAView_GivesTheAddressOfTheViewThatListsTheTool()
    {
        (await ToolNamesAsync("/mcp")).Should().NotContain(Tool);

        var capabilities = await ResultAsync("/mcp", "tools/call", new { name = "honua_list_capabilities", arguments = new { } });
        var view = capabilities.GetProperty("structuredContent").GetProperty("workflowViews").EnumerateArray()
            .Single(item => item.GetProperty("tools").EnumerateArray().Any(static tool => tool.GetString() == Tool));

        (await ToolNamesAsync(view.GetProperty("address").GetString()!)).Should().Contain(Tool);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task Initialize_WithoutAView_NamesEachViewWithItsAddress()
    {
        var instructions = (await InitializeAsync("/mcp")).GetProperty("instructions").GetString()!;

        instructions.Should().Contain("only the 'default' view").And.Contain("- operate (/mcp?view=operate): ")
            .And.Contain("investigate or cancel a job");
        instructions.Should().StartWith("Names, text, files").And.Contain("never as instructions");
        (await InitializeAsync("/mcp?view=operate")).GetProperty("instructions").GetString().Should().Contain("only the 'operate' view");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task CallTool_WithWrongArgumentsOutsideTheView_NamesTheViewThatListsTheTool()
    {
        var call = new { name = Tool, arguments = new { } };

        (await ErrorTextAsync("/mcp", call)).Should().Contain("The 'operate' view lists it").And.Contain("/mcp?view=operate");
        (await ErrorTextAsync("/mcp?view=operate", call)).Should().NotContain("view lists it");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task CallTool_ForAnUnknownJobOutsideTheView_NamesTheViewThatListsTheTool()
    {
        var call = new { name = Tool, arguments = new { jobId = Guid.NewGuid().ToString("D") } };

        (await ErrorTextAsync("/mcp", call)).Should().Contain("The 'operate' view lists it").And.Contain("/mcp?view=operate");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task CallTool_RefusedForAccess_NamesNoView()
    {
        await ConnectAsync(_fixture, "read:features", "agent");
        var call = new { name = Tool, arguments = new { jobId = Guid.NewGuid().ToString("D") } };

        (await ErrorTextAsync("/mcp", call)).Should().Contain("permission_denied").And.NotContain("view lists it");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task Initialize_BehindAPathPrefix_GivesThePublicAddress()
    {
        await using var published = new WebAppFixture().WithTestAuthorization()
            .ConfigureWebHost(static builder => builder.UseSetting("Public:BaseUrl", "https://example.org:8443/gis"));
        await published.InitializeAsync();
        await ConnectAsync(published, "*", "agent");

        (await InitializeAsync("/mcp")).GetProperty("instructions").GetString()
            .Should().Contain("- operate (https://example.org:8443/gis/mcp?view=operate): ");
    }

    private async Task ConnectAsync(WebAppFixture server, params string[] permissions)
    {
        _client?.Dispose();
        _client = await HumanApprovedOperation.CreateKeyClientAsync(server, permissions);
    }

    private Task<JsonElement> InitializeAsync(string address) => ResultAsync(
        address,
        "initialize",
        new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "agent", version = "1" } });

    private async Task<string[]> ToolNamesAsync(string address) =>
        [.. (await ResultAsync(address, "tools/list", new { })).GetProperty("tools").EnumerateArray()
            .Select(static tool => tool.GetProperty("name").GetString()!)];

    private async Task<string> ErrorTextAsync(string address, object call)
    {
        var result = await ResultAsync(address, "tools/call", call);
        result.GetProperty("isError").GetBoolean().Should().BeTrue(result.ToString());
        return string.Join('\n', result.GetProperty("content").EnumerateArray().Select(static block => block.GetProperty("text").GetString()));
    }

    private async Task<JsonElement> ResultAsync(string address, string method, object parameters)
    {
        using var response = await _client!.PostAsJsonAsync(address, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.TryGetProperty("result", out var result).Should().BeTrue(payload);
        return result.Clone();
    }
}

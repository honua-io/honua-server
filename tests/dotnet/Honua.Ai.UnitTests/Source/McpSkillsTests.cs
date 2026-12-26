// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Ai.Protocols.Mcp.Views;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpSkillsTests
{
    private static readonly string?[] DeploymentNeutralSkills =
        ["honua-exports", "honua-ops", "honua-services", "honua-wildfire-burn-impact"];

    private static readonly string[] ComposeOnlyMarkers = ["docker compose", "quickstart.py", "18082", ".env", "AGENTS.md"];

    private readonly McpDataAccessSurface _surface = new([], [],
        NullLogger<McpDataAccessSurface>.Instance, limits: new McpSurfaceLimits(2, 20));

    [UnitTest]
    public async Task List_PagesAllSkillsWithoutDuplicates_AndRejectsMalformedCursor()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var response = await DispatchAsync("skills/list", JsonSerializer.Serialize(new { cursor }));
            Assert.Null(response.Error);
            var result = response.Result!.Value;
            foreach (var skill in result.GetProperty("skills").EnumerateArray())
                Assert.True(names.Add(skill.GetProperty("uri").GetString()!));
            cursor = result.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);
        Assert.Equal(DeploymentNeutralSkills.Length, names.Count);
        var invalid = await DispatchAsync("skills/list", "{\"cursor\":\"garbage\"}");
        Assert.Equal(-32602, invalid.Error!.Code);
    }

    [UnitTest]
    public async Task LegacyRequest_DoesNotExposeSkillsMethods()
    {
        var response = await DispatchAsync("skills/list", "{}", new DefaultHttpContext());
        Assert.Equal(-32601, response.Error!.Code);
    }

    [UnitTest]
    public async Task Read_RequiresAuthentication_AndRejectsPartialSkillFiles()
    {
        const string parameters = "{\"uri\":\"skill://honua-services/SKILL.md\"}";
        var anonymous = await DispatchAsync("resources/read", parameters, new DefaultHttpContext());
        Assert.NotNull(anonymous.Error);
        var whole = await DispatchAsync("resources/read", parameters);
        Assert.Null(whole.Error);
        var result = whole.Result!.Value;
        Assert.False(result.TryGetProperty("nextCursor", out _));
        Assert.True(result.GetProperty("contents")[0].GetProperty("text").GetString()!.Length > 20);
        var partial = await DispatchAsync("resources/read",
            "{\"uri\":\"skill://honua-services/SKILL.md\",\"maxChars\":20}");
        Assert.Equal(-32602, partial.Error!.Code);
    }

    [UnitTest]
    public async Task List_ServesOnlySkillsThatWorkOnAnyInstall()
    {
        var skills = OperatingSkillsResource.Instance.Skills
            .Select(skill => skill.Frontmatter.GetProperty("name").GetString())
            .ToArray();
        Assert.Equal(DeploymentNeutralSkills, skills);

        foreach (var (uri, text) in await ReadServedFilesAsync())
        {
            foreach (var composeOnly in ComposeOnlyMarkers)
                Assert.False(text.Contains(composeOnly, StringComparison.Ordinal), $"{uri} names '{composeOnly}'");
        }
    }

    [UnitTest]
    public async Task ServedSkills_NameOnlyToolsInTheViewsTheyName()
    {
        foreach (var skill in OperatingSkillsResource.Instance.Skills)
        {
            var texts = await ReadSkillFilesAsync(skill);
            var views = texts.SelectMany(text => ViewReference().Matches(text))
                .Select(match => McpWorkflowViewCatalog.Find(match.Groups[1].Value))
                .ToArray();
            Assert.All(views, view => Assert.NotNull(view));
            foreach (var tool in texts.SelectMany(text => ToolReference().Matches(text)).Select(match => match.Value).Distinct())
            {
                Assert.True(views.Any(view => view!.FindStageIndex(tool) >= 0),
                    $"{skill.Uri} names {tool}, which none of the views it names lists");
            }
        }
    }

    [UnitTest]
    public void Describe_GivesEverySkillFileADescription()
    {
        var descriptors = OperatingSkillsResource.Instance.Describe();
        Assert.NotEmpty(descriptors);
        Assert.All(descriptors, descriptor => Assert.False(string.IsNullOrWhiteSpace(descriptor.Description)));
    }

    [UnitTest]
    public async Task FeatureCatalog_StandardRead_ReturnsCompleteJson()
    {
        var jobService = NSubstitute.Substitute.For<Honua.Geoprocessing.IGeoprocessingJobService>();
        var catalog = new FeatureCatalogResource(jobService, NullLogger<FeatureCatalogResource>.Instance);
        var surface = new McpDataAccessSurface([], [catalog],
            NullLogger<McpDataAccessSurface>.Instance, limits: new McpSurfaceLimits(2, 20));
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.Items[McpModernProtocol.RequestItemKey] = true;
        var request = JsonSerializer.Deserialize(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"resources/read\",\"params\":{\"uri\":\"honua://catalog/features\"}}",
            McpJsonContext.Default.McpJsonRpcRequest)!;
        var response = (await surface.DispatchAsync(context, request, CancellationToken.None))!;
        Assert.Null(response.Error);
        var result = response.Result!.Value;
        Assert.False(result.TryGetProperty("nextCursor", out _));
        var jsonContent = result.GetProperty("contents").EnumerateArray()
            .Single(item => item.TryGetProperty("mimeType", out var mime) && mime.GetString() == "application/json");
        var text = jsonContent.GetProperty("text").GetString()!;
        Assert.True(text.Length > McpPagination.MaxResourceReadChars);
        using var parsed = JsonDocument.Parse(text);
        Assert.True(parsed.RootElement.TryGetProperty("entries", out _));
    }

    [UnitTest]
    public async Task ServedSkills_QuoteTheProposalArgumentLimit()
    {
        var services = OperatingSkillsResource.Instance.Skills.Single(skill => skill.Uri == "skill://honua-services/SKILL.md");
        var quoted = (await ReadSkillFilesAsync(services))
            .SelectMany(text => KilobyteLimit().Matches(text))
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 1024)
            .Distinct()
            .ToArray();
        Assert.Equal(McpApprovedToolCall.MaxProposedArgumentsBytes, Assert.Single(quoted));
    }

    private static async Task<IReadOnlyList<(string Uri, string Text)>> ReadServedFilesAsync()
    {
        var files = new List<(string, string)>();
        foreach (var skill in OperatingSkillsResource.Instance.Skills)
        {
            foreach (var resource in skill.Resources)
                files.Add((resource.Uri, await ReadTextAsync(resource.Uri)));
        }

        return files;
    }

    private static async Task<string[]> ReadSkillFilesAsync(McpSkill skill)
    {
        var texts = new List<string>();
        foreach (var resource in skill.Resources)
            texts.Add(await ReadTextAsync(resource.Uri));
        return [.. texts];
    }

    private static async Task<string> ReadTextAsync(string uri)
    {
        var result = await OperatingSkillsResource.Instance.ReadAsync(new DefaultHttpContext(), uri, CancellationToken.None);
        return Assert.Single(result.Contents).Text ?? string.Empty;
    }

    [GeneratedRegex(@"\?view=([a-z]+)")]
    private static partial Regex ViewReference();

    [GeneratedRegex(@"\bhonua_[a-z0-9_]+\b")]
    private static partial Regex ToolReference();

    [GeneratedRegex(@"\b(\d+) KB\b")]
    private static partial Regex KilobyteLimit();

    private async Task<McpJsonRpcResponse> DispatchAsync(string method, string parameters, HttpContext? context = null)
    {
        if (context is null)
        {
            context = McpTestFactory.AuthenticatedHttpContext();
            context.Items[McpModernProtocol.RequestItemKey] = true;
        }
        var request = JsonSerializer.Deserialize(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":" + JsonSerializer.Serialize(method) + ",\"params\":" + parameters + "}",
            McpJsonContext.Default.McpJsonRpcRequest)!;
        return (await _surface.DispatchAsync(context, request, CancellationToken.None))!;
    }
}

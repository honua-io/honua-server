// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Views;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpWorkflowViewTests
{
    [UnitTest]
    public async Task ToolsList_OperateView_ExposesCanonicalReleaseProposalsWithinBudget()
    {
        var surface = BuildFullSurface();
        var full = await surface.GetAllToolsAsync();
        var view = await ListToolsAsync(surface, McpWorkflowViewCatalog.OperateViewName);

        view.Names.Should().Contain([
            "honua_platform_release_status",
            "honua_propose_platform_release_convergence",
            "honua_propose_rollback",
        ]);
        StageOf(view, "release").Should().BeEquivalentTo([
            "honua_propose_platform_release_convergence",
            "honua_propose_rollback",
        ]);
        view.NextCursor.Should().BeNull();
        view.Tools.Length.Should().BeLessThanOrEqualTo(48);
        view.Meta.GetProperty("descriptorBytes").GetInt32().Should().BeLessThanOrEqualTo(128 * 1024);
        view.Tools.Should().OnlyContain(tool => Encoding.UTF8.GetByteCount(tool.GetRawText()) <= 16 * 1024);
        foreach (var tool in view.Tools)
        {
            var canonical = full.Single(candidate => candidate.Name == tool.GetProperty("name").GetString());
            JsonSerializer.Serialize(canonical.Describe(), McpJsonContext.Default.McpToolDescriptor)
                .Should().Be(tool.GetRawText());
        }
    }

    [UnitTest]
    public async Task ToolsList_OperateView_RequiresAuthenticationForReleaseDiscovery()
    {
        var surface = BuildFullSurface();
        var anonymous = McpTestFactory.AnonymousHttpContext();

        (await ListToolsAsync(surface, McpWorkflowViewCatalog.OperateViewName, anonymous))
            .Names.Should().BeEmpty();
    }
}

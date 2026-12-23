// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Views;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpWorkflowViewTests
{
    private static readonly string[] OperateReadToolNames =
    [
        "honua_list_imports",
        "honua_get_import_report",
        "honua_list_proposals",
    ];

    [UnitTest]
    public async Task ToolsList_OperateView_ExposesReadOnlyImportReportAndProposalTools()
    {
        var surface = BuildFullSurface();
        var view = await ListToolsAsync(surface, McpWorkflowViewCatalog.OperateViewName);

        view.Names.Should().Contain(OperateReadToolNames);
        view.Names.Length.Should().BeLessThanOrEqualTo(48);
        view.NextCursor.Should().BeNull();
        foreach (var name in OperateReadToolNames)
        {
            Annotation(view, name, "readOnlyHint").Should().BeTrue($"{name} is read-only");
        }
    }
}

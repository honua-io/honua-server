// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;

namespace Honua.Ai.Protocols.Mcp.Views;

internal static class McpWorkflowViewDescriptorClassifier
{
    public static McpToolDescriptor Describe(IMcpTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return tool.Describe();
    }
}

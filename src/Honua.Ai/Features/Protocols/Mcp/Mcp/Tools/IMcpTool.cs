// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal enum McpToolSideEffectClass
{
    ReadOnly,
    DraftAuthoring,
    ProposesChange,
    MutatesState,
}

internal enum McpToolOutputTrust
{
    Untrusted,
    TrustedSystem,
}

internal sealed record McpToolApprovalPolicy(string PolicyRef, string Guidance);

internal interface IMcpTool
{
    string Name { get; }

    string WorkflowFamily { get; }

    McpToolSideEffectClass SideEffectClass { get; }

    McpToolOutputTrust OutputTrust => McpToolOutputTrust.Untrusted;

    McpToolApprovalPolicy? ApprovalPolicy => null;

    McpToolDescriptor Describe();

    Task AuthorizeAsync(HttpContext httpContext, CancellationToken cancellationToken) => Task.CompletedTask;

    Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken);
}

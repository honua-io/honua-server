// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Mrtr;
using Honua.Core.Features.Guardrails.Domain;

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

// A state-changing tool whose agent call becomes a proposal one person approves. The central
// approval gate calls ProposeAsync instead of InvokeAsync for an agent caller; the proposal
// must have no side effect beyond recording what will run.
internal interface IMcpProposingTool : IMcpTool, IMcpInputRequiredTool
{
    // The operation id its proposals carry; a geoprocessing proposal carries none.
    string? ProposalOperationId => null;

    // True when InvokeAsync itself answers the retry of a direct call that filed a proposal.
    bool ResumesDirectCalls => false;

    bool IMcpInputRequiredTool.Resumes(McpRequestStateKind kind) => kind == McpRequestStateKind.Approval;

    Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken);
}

// A tool whose agent call is filed as an agent.tool-call proposal and, once a person approves it,
// replayed with the same arguments on the approving person's request.
internal interface IMcpApprovedReplayTool : IMcpProposingTool
{
    string? IMcpProposingTool.ProposalOperationId => McpApprovedToolCall.OperationId;

    IReadOnlyList<ReplayedOperation> ReplayedOperations { get; }

    // Resolves the exact operations performed for a specific invocation's arguments.
    IReadOnlyList<ReplayedOperation> ResolveReplayedOperations(JsonElement arguments) => ReplayedOperations;

    // The job the call reads or acts on, when it has one.
    string? SourceJobId(JsonElement arguments);

    // What the approving person reads: the kind of change and its concrete effect in plain words.
    McpProposalDescription DescribeProposal(JsonElement arguments);
}

internal sealed record McpProposalDescription(OperationClass Kind, string Summary);

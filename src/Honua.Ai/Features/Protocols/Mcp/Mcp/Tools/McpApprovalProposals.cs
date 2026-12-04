// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed record McpProposalReceipt
{
    public required string ProposalId { get; init; }

    public required string Summary { get; init; }

    public required string NextStep { get; init; }

    public string? PolicyRef { get; init; }
}

internal static class McpApprovalProposals
{
    public const string HowToApprove =
        "One person approves or rejects this proposal in Console Approvals. An agent cannot approve it, "
        + "and nothing runs until it is approved.";

    public const string Unresolved =
        "Rejected, Expired or Failed means it did not run and will not run; propose again if it is still needed.";

    public const string ProposalSchemaProperties = """
        "requiresApproval": { "type": "boolean" },
        "proposalId": { "type": "string", "description": "Approval proposal a person approves in Console Approvals." },
        "proposalUri": { "type": "string", "description": "Read until resolved: honua://proposals/{proposalId}." },
        "summary": { "type": "string", "description": "What runs once the proposal is approved." },
        "approval": { "type": "string" },
        "nextStep": { "type": "string" },
        "policyRef": { "type": ["string", "null"] }
        """;

    public const string ProposalSchemaBranch = """
        { "required": ["status", "requiresApproval", "proposalId", "proposalUri", "nextStep"] }
        """;

    public static McpToolsCallResult Result(McpProposalReceipt receipt)
        => McpToolHelpers.SuccessResult(
            new McpApprovalProposalOutput
            {
                ProposalId = receipt.ProposalId,
                ProposalUri = McpResourceUris.ProposalUri(receipt.ProposalId),
                Summary = receipt.Summary,
                NextStep = receipt.NextStep,
                PolicyRef = receipt.PolicyRef,
            },
            McpJsonContext.Default.McpApprovalProposalOutput);
}

internal sealed class McpApprovalProposalOutput
{
    [JsonPropertyName("status")]
    public string Status { get; init; } = McpApprovalStatus.Canonical;

    [JsonPropertyName("requiresApproval")]
    public bool RequiresApproval { get; init; } = true;

    [JsonPropertyName("proposalId")]
    public required string ProposalId { get; init; }

    [JsonPropertyName("proposalUri")]
    public required string ProposalUri { get; init; }

    [JsonPropertyName("summary")]
    public required string Summary { get; init; }

    [JsonPropertyName("approval")]
    public string Approval { get; init; } = McpApprovalProposals.HowToApprove;

    [JsonPropertyName("nextStep")]
    public required string NextStep { get; init; }

    [JsonPropertyName("policyRef")]
    public string? PolicyRef { get; init; }
}

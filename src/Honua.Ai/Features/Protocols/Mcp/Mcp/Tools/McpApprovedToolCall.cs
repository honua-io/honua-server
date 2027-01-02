// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Ai.Protocols.Mcp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed record McpToolCallProposal
{
    public required IMcpApprovedReplayTool Tool { get; init; }

    public required JsonElement? Arguments { get; init; }

    public required string NextStep { get; init; }
}

// An agent's call to a state-changing tool is filed as one proposal holding the tool name and its
// exact arguments. After a person approves it, the approval request replays that call once, under
// the approving person's authority, so what runs is exactly what was approved.
internal static class McpApprovedToolCall
{
    public const string OperationId = "agent.tool-call";

    public const string ToolNameParameter = "toolName";

    public const string ArgumentsParameter = "arguments";

    // The full arguments live only in the request parameters and the replay payload, so a proposal
    // carries a call, not a dataset.
    public const int MaxProposedArgumentsBytes = 256 * 1024;

    private const string ApprovedReplayItemKey = "honua.mcp.approved-tool-call";

    private const string ReplayedProposerItemKey = "honua.mcp.approved-tool-call.proposer";

    private const string ProposingItemKey = "honua.mcp.proposing-tool-call";

    private const string AuthorizationOutcome = "tool-authorized";

    public static string? StringArgument(JsonElement arguments, string name)
        => arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;

    public static bool IsApprovedReplay(HttpContext httpContext)
        => httpContext.Items.ContainsKey(ApprovedReplayItemKey);

    // The approval being replayed, which also covers the operations the tool performs for it.
    public static OperationApprovalCoverage? ReplayedApproval(HttpContext httpContext)
        => httpContext.Items.TryGetValue(ApprovedReplayItemKey, out var coverage) ? coverage as OperationApprovalCoverage : null;

    // The replay runs under the approving person's sign-in; the proposing agent is kept so the work stays attributed to it.
    public static string? ReplayedProposer(HttpContext httpContext)
        => httpContext.Items.TryGetValue(ReplayedProposerItemKey, out var proposer) ? proposer as string : null;

    public static IDisposable BeginApprovedReplay(HttpContext httpContext, OperationApprovalCoverage approval, string? proposerActorId)
    {
        httpContext.Items[ApprovedReplayItemKey] = approval;
        if (!string.IsNullOrWhiteSpace(proposerActorId))
        {
            httpContext.Items[ReplayedProposerItemKey] = proposerActorId;
        }

        return new ItemScope(httpContext, [ApprovedReplayItemKey, ReplayedProposerItemKey]);
    }

    // A proposal is filed only from the tool's own proposal path, after the tool has checked the
    // caller and the target; submitting the operation any other way is refused.
    public static bool IsProposingFromTool(HttpContext httpContext, string toolName)
        => httpContext.Items.TryGetValue(ProposingItemKey, out var proposing)
            && string.Equals(proposing as string, toolName, StringComparison.Ordinal);

    private static readonly JsonWriterOptions CanonicalWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string CanonicalArguments(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } value)
        {
            return "{}";
        }

        EnsureNoDuplicatePropertyNames(value);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            value.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void EnsureNoDuplicatePropertyNames(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                EnsureObjectHasUniqueProperties(element);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    EnsureNoDuplicatePropertyNames(item);
                }

                break;
        }
    }

    private static void EnsureObjectHasUniqueProperties(JsonElement element)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name))
            {
                throw new GeoprocessingValidationException(
                    $"The call's arguments contain duplicate property name '{property.Name}'.");
            }

            EnsureNoDuplicatePropertyNames(property.Value);
        }
    }

    public static void EnsureWithinProposalLimit(string canonicalArguments)
    {
        var byteCount = MeasureArgumentBytes(canonicalArguments);
        if (byteCount > MaxProposedArgumentsBytes)
        {
            throw new GeoprocessingValidationException(
                $"The call's arguments are {byteCount:N0} bytes, above the {MaxProposedArgumentsBytes:N0}-byte limit "
                + "for a call filed for approval. Put the data at a URL and import it with honua_admin_import_upload_url, "
                + "then publish the table with honua_publish_service.");
        }
    }

    // Measure string values by their unescaped UTF-8 payload so quotes and non-ASCII text do not count multiple times.
    internal static int MeasureArgumentBytes(string canonicalArguments)
    {
        try
        {
            using var document = JsonDocument.Parse(canonicalArguments);
            return MeasureJsonElementBytes(document.RootElement);
        }
        catch (JsonException)
        {
            return Encoding.UTF8.GetByteCount(canonicalArguments);
        }
    }

    private static int MeasureJsonElementBytes(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => 2 + Encoding.UTF8.GetByteCount(element.GetString() ?? string.Empty),
            JsonValueKind.Object => MeasureObjectBytes(element),
            JsonValueKind.Array => MeasureArrayBytes(element),
            _ => Encoding.UTF8.GetByteCount(element.GetRawText()),
        };

    private static int MeasureObjectBytes(JsonElement element)
    {
        var total = 2;
        var count = 0;
        foreach (var property in element.EnumerateObject())
        {
            if (count++ > 0)
            {
                total++;
            }

            total += 2 + Encoding.UTF8.GetByteCount(property.Name) + 1 + MeasureJsonElementBytes(property.Value);
        }

        return total;
    }

    private static int MeasureArrayBytes(JsonElement element)
    {
        var total = 2;
        var count = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (count++ > 0)
            {
                total++;
            }

            total += MeasureJsonElementBytes(item);
        }

        return total;
    }

    public static async Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        McpToolCallProposal proposal,
        CancellationToken cancellationToken)
    {
        var arguments = CanonicalArguments(proposal.Arguments);
        EnsureWithinProposalLimit(arguments);
        await EnsureReplayCanActOnSourceJobAsync(httpContext, proposal, cancellationToken).ConfigureAwait(false);
        var handle = await SubmitProposalAsync(httpContext, new ProposedCall(proposal.Tool.Name, arguments), cancellationToken)
            .ConfigureAwait(false);
        var alreadyFiled = handle.Reason == OperationDispatcher.AlreadyFiledReason;
        if ((handle.Status != OperationHandleStatus.RequiresApproval && !alreadyFiled) || string.IsNullOrWhiteSpace(handle.ProposalId))
        {
            throw new GeoprocessingApprovalRequiredException(
                $"operator.agent.mcp.{proposal.Tool.Name}",
                handle.Reason ?? "The call could not be filed as a proposal for human approval.");
        }

        return McpApprovalProposals.Result(new McpProposalReceipt
        {
            ProposalId = handle.ProposalId,
            Summary = Describe(proposal.Tool, arguments).Summary,
            NextStep = proposal.NextStep + " " + McpApprovalProposals.Unresolved,
            AlreadyFiled = alreadyFiled,
        });
    }

    // After approval, the replay checks again that the proposer still reads the source job, from the grants
    // stored with its API key. A proposal that check would refuse is refused before anyone is asked to approve it.
    private static async Task EnsureReplayCanActOnSourceJobAsync(
        HttpContext httpContext, McpToolCallProposal proposal, CancellationToken cancellationToken)
    {
        var tool = proposal.Tool;
        if (proposal.Arguments is not { } arguments || tool.SourceJobId(arguments) is not { } jobId)
        {
            return;
        }

        if (!AuthenticationExtensions.IsApiKeyActor(McpAuthorizationHelper.ResolveActorId(httpContext.User)))
        {
            throw new GeoprocessingPreconditionFailedException(
                $"{tool.Name} acts on a job, and its proposal can run after approval only when the agent signs in with an "
                + "agent API key (X-API-Key). Call it again signed in with an agent API key from your Honua administrator.");
        }

        var refusal = httpContext.RequestServices.GetService<IMcpSourceJobAccess>() is { } access
            ? await access.RefusalAsync(jobId, PublishServiceTool.PolicyContext(httpContext, AuthorizationOutcome), cancellationToken)
                .ConfigureAwait(false)
            : null;
        if (refusal is not null)
        {
            throw new GeoprocessingPreconditionFailedException(
                $"No proposal was filed for {tool.Name}: the proposing agent {refusal}. "
                + "Call it with the API key that submitted the job, or run the work again with this key and use the new job.");
        }
    }

    private sealed record ProposedCall(string ToolName, string Arguments);

    private static async Task<OperationHandle> SubmitProposalAsync(
        HttpContext httpContext,
        ProposedCall call,
        CancellationToken cancellationToken)
    {
        var invoker = httpContext.RequestServices.GetService<IOperationInvoker>()
            ?? throw new GeoprocessingPreconditionFailedException(
                "The approval lane is unavailable in this composition, so the call cannot be proposed.");
        var request = new OperationRequest
        {
            OperationId = OperationId,
            Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [ToolNameParameter] = call.ToolName,
                [ArgumentsParameter] = call.Arguments,
            },
        };
        httpContext.Items[ProposingItemKey] = call.ToolName;
        using (new ItemScope(httpContext, [ProposingItemKey]))
        {
            return await invoker
                .SubmitAsync(request, PublishServiceTool.PolicyContext(httpContext, AuthorizationOutcome), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public static McpProposalDescription Describe(IMcpApprovedReplayTool tool, string canonicalArguments)
    {
        using var document = JsonDocument.Parse(canonicalArguments);
        return tool.DescribeProposal(document.RootElement);
    }

    private sealed class ItemScope(HttpContext httpContext, string[] keys) : IDisposable
    {
        public void Dispose()
        {
            foreach (var key in keys)
            {
                httpContext.Items.Remove(key);
            }
        }
    }
}

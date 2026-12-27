// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Ai.Protocols.Mcp.Tools;

namespace Honua.Server.Features.Operations;

// A proposal as a person reviews it. Each credential value is replaced at its own place.
internal sealed record ProposalContentView
{
    private const string UnreadableChange =
        "This proposal cannot be approved: the change is not valid JSON and cannot be shown. Reject it, and propose the change again.";

    private const string UnfinishedChange =
        "This proposal cannot be approved: the change takes too long to read and cannot be shown. Reject it, and propose a smaller change.";

    private const string ArgumentsLine = "arguments: ";

    private static readonly ConditionalWeakTable<OperationProposal, ProposalContentView> Views = [];

    public string? ExecutionPayload { get; private init; }

    public string Summary { get; private init; } = string.Empty;

    public IReadOnlyList<string> Diff { get; private init; } = [];

    public IReadOnlyList<string> DiffWithoutExecutionPayload { get; private init; } = [];

    public IReadOnlyList<string> DryRun { get; private init; } = [];

    public IReadOnlyList<string> Warnings { get; private init; } = [];

    public IReadOnlyList<string> BlockingReasons { get; private init; } = [];

    public int ReplacedValues { get; private init; }

    public int Pictures { get; private init; }

    // Why the change cannot be approved, or null when all of it is shown.
    public string? Refusal { get; private init; }

    public static ProposalContentView Of(OperationProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return Views.GetValue(proposal, static key => Read(key));
    }

    public static string SummaryOf(OperationProposal proposal) => Of(proposal).Summary;

    private static ProposalContentView Read(OperationProposal proposal)
    {
        try
        {
            return Show(proposal, WriterFor(proposal.OperationId));
        }
        catch (RegexMatchTimeoutException)
        {
            return new ProposalContentView { Refusal = UnfinishedChange, BlockingReasons = IsOpen(proposal) ? [UnfinishedChange] : [] };
        }
    }

    // A license file is named by its size and digest. The key of an uploaded object says where the file goes.
    private static ReviewContentWriter WriterFor(string? operationId) => operationId switch
    {
        "admin.license.upload" => new ReviewContentWriter { FileField = "body" },
        "admin.import.upload-object" => new ReviewContentWriter { TargetField = "key" },
        _ => new ReviewContentWriter(),
    };

    private static ProposalContentView Show(OperationProposal proposal, ReviewContentWriter writer)
    {
        var plan = proposal.Plan;
        var hasPayload = !string.IsNullOrWhiteSpace(plan.ExecutionPayload);
        var payload = hasPayload ? writer.TryWriteDocument(plan.ExecutionPayload!) : null;
        writer.ReadPlan();
        var summary = ShowSummary(proposal, writer);
        string[] diff = [.. plan.Diff.Select(line => ShowDiffLine(proposal, line, writer))];
        string[] diffWithoutPayload = ShowDiffWithoutPayload(proposal, payload, diff);
        string[] dryRun = [.. plan.DryRun.Select(line => ReviewText.Escape(writer.ShowLine(line, "dryRun")))];
        string[] warnings = [.. plan.Warnings.Select(warning => ReviewText.Escape(writer.ShowPlainText(warning, "warnings")))];
        string[] reasons = [.. plan.BlockingReasons.Select(reason => ReviewText.Escape(writer.ShowPlainText(reason, "blockingReasons")))];
        var refusal = hasPayload && payload is null ? UnreadableChange : writer.Refusal;
        return new ProposalContentView
        {
            ExecutionPayload = payload is null ? null : ReviewText.Escape(payload),
            Summary = summary,
            Diff = diff,
            DiffWithoutExecutionPayload = diffWithoutPayload,
            DryRun = dryRun,
            Warnings = [.. warnings, .. CountWarnings(writer)],
            BlockingReasons = refusal is null || !IsOpen(proposal) ? reasons : [.. reasons, refusal],
            ReplacedValues = writer.ReplacedValues,
            Pictures = writer.Pictures,
            Refusal = refusal,
        };
    }

    private static string ShowSummary(OperationProposal proposal, ReviewContentWriter writer)
    {
        var summary = ReviewText.Escape(writer.ShowPlainText(proposal.Plan.Summary, "summary"));
        var isReason = proposal.Kind == OperationClass.AdminConfigChange && summary.Length > 0 && proposal.Plan.Summary == proposal.Audit?.Reason;
        return isReason ? $"Reason given by the requester: {summary}" : summary;
    }

    private static string ShowDiffLine(OperationProposal proposal, string line, ReviewContentWriter writer)
        => proposal.OperationId == McpApprovedToolCall.OperationId && line.StartsWith(ArgumentsLine, StringComparison.Ordinal)
            ? $"{ArgumentsLine}shown in executionPayload"
            : ReviewText.Escape(writer.ShowLine(line, "diff"));

    private static string[] ShowDiffWithoutPayload(OperationProposal proposal, string? payload, string[] diff)
    {
        if (proposal.OperationId != McpApprovedToolCall.OperationId)
        {
            return diff;
        }

        var argumentsLine = ReviewText.Escape(ProposalInlineData.ArgumentsLineFromPayload(payload));
        return [.. proposal.Plan.Diff.Select((line, index) =>
            line.StartsWith(ArgumentsLine, StringComparison.Ordinal) ? argumentsLine : diff[index])];
    }

    private static IEnumerable<string> CountWarnings(ReviewContentWriter writer)
    {
        if (writer.ReplacedValues > 0)
        {
            var values = writer.ReplacedValues == 1
                ? "1 credential value is"
                : string.Create(CultureInfo.InvariantCulture, $"{writer.ReplacedValues} credential values are");
            yield return $"{values} replaced with {CredentialText.Marker}.";
        }

        if (writer.Pictures > 0)
        {
            yield return writer.Pictures == 1
                ? "1 picture is not shown."
                : string.Create(CultureInfo.InvariantCulture, $"{writer.Pictures} pictures are not shown.");
        }
    }

    private static bool IsOpen(OperationProposal proposal)
        => proposal.Status is OperationProposalStatus.Planned or OperationProposalStatus.AwaitingApproval;
}

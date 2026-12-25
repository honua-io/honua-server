// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.ControlPlane.Abstractions;

namespace Honua.Infrastructure.Monitoring;

// Sums up a platform release convergence from what happened to each of its targets.
internal static class PlatformConvergenceOutcome
{
    internal const string AlreadyConverged = "already-converged";
    internal const string SkippedPinned = "skipped-pinned";

    // The most serious target outcome names the whole call when nothing was filed.
    private static readonly string[] RefusalsBySeverity =
        [nameof(OperationGatewayOutcome.Failed), nameof(OperationGatewayOutcome.Indeterminate), "unavailable"];

    internal static (string Outcome, string? Message) Of(IReadOnlyCollection<McpConvergenceTargetOutput> targets)
    {
        if (targets.Count == 0)
        {
            return (nameof(OperationGatewayOutcome.Blocked), "No proposal was filed: this server has no deploy target.");
        }

        if (targets.All(static target => target.Outcome == SkippedPinned))
        {
            return (nameof(OperationGatewayOutcome.Blocked),
                "No proposal was filed: every target pins an explicit artifact that diverges from the release.");
        }

        var refused = targets.Where(static target => !IsSettled(target)).ToArray();
        if (refused.Length == 0)
        {
            return ("completed", null);
        }

        var message = $"No proposal was filed for {string.Join("; ", refused.Select(Describe))}";
        return targets.Any(StartedChange)
            ? ("partial", message)
            : (RefusalsBySeverity.FirstOrDefault(severity => refused.Any(target => target.Outcome == severity))
                ?? nameof(OperationGatewayOutcome.Blocked), message);
    }

    private static bool IsSettled(McpConvergenceTargetOutput target)
        => StartedChange(target) || target.Outcome is AlreadyConverged or SkippedPinned;

    private static bool StartedChange(McpConvergenceTargetOutput target)
        => target.Outcome is nameof(OperationGatewayOutcome.ProposalCreated) or nameof(OperationGatewayOutcome.Executed);

    private static string Describe(McpConvergenceTargetOutput target)
        => $"{target.TargetId} ({target.Outcome}): {target.Message}";
}

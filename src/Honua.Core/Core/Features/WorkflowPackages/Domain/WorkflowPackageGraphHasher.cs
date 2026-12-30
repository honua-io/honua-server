// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Orchestration.Domain;

namespace Honua.Core.Features.WorkflowPackages.Domain;

// Version creation compares this hash under the package-row lock so a draft that changed after validation cannot be stored under another graph's hash.
public static class WorkflowPackageGraphHasher
{
    public static string Compute(WorkflowGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        // Length-prefix every field. Raw ':' and '=' inside parameter values must not
        // compare equal to a different parameter split (for example "a=b:c=d" versus a=b, c=d).
        var nodes = graph.Nodes;
        var edges = graph.Edges;
        var builder = new StringBuilder();
        AppendField(builder, graph.SchemaVersion);
        AppendField(builder, graph.WorkerProfile);
        AppendNodes(builder, nodes);
        AppendEdges(builder, edges);
        AppendExecutionSettingsSection(builder, nodes);
        AppendScheduleAndCounts(builder, nodes, edges);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void AppendNodes(StringBuilder builder, IReadOnlyList<WorkflowNode> nodes)
    {
        foreach (var node in nodes.OrderBy(static node => node?.NodeId, StringComparer.Ordinal))
        {
            if (node is null)
            {
                AppendField(builder, "__null_node__");
                continue;
            }

            AppendField(builder, node.NodeId);
            AppendField(builder, node.NodeTypeId);
            AppendField(builder, node.WorkerProfile);
            var parameters = node.Parameters.OrderBy(static entry => entry.Key, StringComparer.Ordinal).ToArray();
            builder.Append(parameters.Length.ToString(CultureInfo.InvariantCulture)).Append(';');
            foreach (var parameter in parameters)
            {
                AppendField(builder, parameter.Key);
                AppendField(builder, parameter.Value);
            }
        }
    }

    private static void AppendEdges(StringBuilder builder, IReadOnlyList<WorkflowEdge> edges)
    {
        foreach (var edge in edges
                     .OrderBy(static edge => edge?.SourceNodeId, StringComparer.Ordinal)
                     .ThenBy(static edge => edge?.TargetNodeId, StringComparer.Ordinal)
                     .ThenBy(static edge => edge?.Kind ?? default)
                     .ThenBy(static edge => edge?.SourcePort, StringComparer.Ordinal)
                     .ThenBy(static edge => edge?.TargetPort, StringComparer.Ordinal))
        {
            if (edge is null)
            {
                AppendField(builder, "__null_edge__");
                continue;
            }

            AppendField(builder, edge.SourceNodeId);
            AppendField(builder, edge.TargetNodeId);
            AppendField(builder, edge.Kind.ToString());
            AppendField(builder, edge.SourcePort);
            AppendField(builder, edge.TargetPort);
        }
    }

    private static void AppendExecutionSettingsSection(StringBuilder builder, IReadOnlyList<WorkflowNode> nodes)
    {
        if (!nodes.Any(static node => node is not null && node.HasExecutionSettings()))
        {
            return;
        }

        AppendField(builder, "workflow-execution.v1");
        foreach (var node in nodes
                     .Where(static node => node is not null)
                     .OrderBy(static node => node.NodeId, StringComparer.Ordinal))
        {
            AppendField(builder, node.NodeId);
            AppendExecutionSettings(builder, node);
        }
    }

    private static void AppendScheduleAndCounts(
        StringBuilder builder,
        IReadOnlyList<WorkflowNode> nodes,
        IReadOnlyList<WorkflowEdge> edges)
    {
        // Schedule is intentionally excluded from the graph hash so schedule-only edits
        // do not block version creation of an already-validated workflow graph.
        if (nodes.Count > 1 || edges.Count > 0)
        {
            AppendField(builder, "workflow-graph-counts.v1");
            AppendField(builder, nodes.Count.ToString(CultureInfo.InvariantCulture));
            AppendField(builder, edges.Count.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void AppendExecutionSettings(StringBuilder builder, WorkflowNode node)
    {
        AppendField(builder, node.FailurePolicy.ToString());
        AppendField(builder, node.TimeoutSeconds?.ToString(CultureInfo.InvariantCulture));
        AppendField(builder, node.RetryPolicy is null ? null : "retry");
        if (node.RetryPolicy is { } retry)
        {
            AppendField(builder, retry.MaxAttempts.ToString(CultureInfo.InvariantCulture));
            AppendField(builder, retry.InitialDelaySeconds.ToString(CultureInfo.InvariantCulture));
            AppendField(builder, retry.BackoffMultiplier.ToString("R", CultureInfo.InvariantCulture));
            AppendField(builder, retry.MaxDelaySeconds.ToString(CultureInfo.InvariantCulture));
        }
        AppendField(builder, node.Condition is null ? null : "condition");
        if (node.Condition is { } condition)
        {
            AppendField(builder, condition.SourceStepId);
            AppendField(builder, condition.Kind.ToString());
            AppendField(builder, condition.Threshold.ToString(CultureInfo.InvariantCulture));
            AppendField(builder, condition.ArtifactLabel);
            AppendField(builder, condition.Negate.ToString());
        }
        AppendField(builder, node.ForEach is null ? null : "forEach");
        if (node.ForEach is { } forEach)
        {
            AppendField(builder, forEach.ItemPlaceholder);
            AppendField(builder, forEach.MaxIterations?.ToString(CultureInfo.InvariantCulture));
            AppendField(builder, forEach.Items?.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var item in forEach.Items ?? [])
            {
                AppendField(builder, item);
            }
        }
    }

    private static void AppendField(StringBuilder builder, string? value)
    {
        var text = value ?? string.Empty;
        builder.Append(text.Length.ToString(CultureInfo.InvariantCulture));
        builder.Append(':');
        builder.Append(text);
        builder.Append(';');
    }
}

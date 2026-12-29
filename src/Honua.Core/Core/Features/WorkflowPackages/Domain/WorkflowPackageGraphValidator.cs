// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Orchestration.Domain;

namespace Honua.Core.Features.WorkflowPackages.Domain;

public static class WorkflowPackageGraphValidator
{
    public static WorkflowPackageValidationResult Validate(
        WorkflowGraph graph,
        IReadOnlyDictionary<string, WorkflowNodeDefinition> nodeDefinitions,
        string? packageHash = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(nodeDefinitions);

        // A model can emit "nodes": null / "edges": null (System.Text.Json deserializes an omitted or
        // explicit-null array to null). Normalize to empty so the structural checks below (and the edge
        // wiring scan) report a clean validation failure instead of throwing NullReferenceException ->
        // HTTP 500, which would also defeat the bounded repair loop.
        graph = graph with
        {
            Nodes = graph.Nodes ?? [],
            Edges = graph.Edges ?? []
        };

        var failures = new List<WorkflowPackageValidationFailure>();

        if (graph.Nodes.Count == 0)
        {
            failures.Add(new WorkflowPackageValidationFailure
            {
                Code = "EMPTY_GRAPH",
                Message = "Workflow graph must contain at least one node.",
                FieldPath = "graph.nodes"
            });
        }

        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
        {
            if (node is null)
            {
                failures.Add(NullElementFailure("NULL_NODE", "Every workflow node must be non-null.", "graph.nodes[]"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(node.NodeId))
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "EMPTY_NODE_ID",
                    Message = "Every workflow node must declare a non-empty nodeId.",
                    FieldPath = "graph.nodes[].nodeId"
                });
                continue;
            }

            if (!nodeIds.Add(node.NodeId))
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "DUPLICATE_NODE_ID",
                    Message = $"Duplicate workflow node id '{node.NodeId}'.",
                    FieldPath = $"graph.nodes[{node.NodeId}]"
                });
            }

            if (string.IsNullOrWhiteSpace(node.NodeTypeId))
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "EMPTY_NODE_TYPE",
                    Message = $"Workflow node '{node.NodeId}' must declare a nodeTypeId.",
                    FieldPath = $"graph.nodes[{node.NodeId}].nodeTypeId"
                });
                continue;
            }

            if (!nodeDefinitions.TryGetValue(node.NodeTypeId, out var definition))
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "UNKNOWN_NODE_TYPE",
                    Message = $"Workflow node '{node.NodeId}' references unknown node type '{node.NodeTypeId}'.",
                    FieldPath = $"graph.nodes[{node.NodeId}].nodeTypeId"
                });
                continue;
            }

            if (!definition.CapabilityFlags.Executable)
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "NODE_NOT_EXECUTABLE",
                    Message = $"Workflow node '{node.NodeId}' uses node type '{node.NodeTypeId}', which is not executable on this server.",
                    FieldPath = $"graph.nodes[{node.NodeId}].nodeTypeId"
                });
            }

            // A required parameter is satisfied either by a literal value or by an incoming
            // data edge that wires it from an upstream node's output port.
            var wiredInputs = WiredInputPorts(graph, node.NodeId);
            failures.AddRange(definition.ParameterSchemas
                .Where(parameter => parameter.Required
                    && (node.Parameters is null || !node.Parameters.ContainsKey(parameter.Name))
                    && !wiredInputs.Contains(parameter.Name))
                .Select(parameter => new WorkflowPackageValidationFailure
                {
                    Code = "MISSING_REQUIRED_PARAMETER",
                    Message = $"Workflow node '{node.NodeId}' is missing required parameter '{parameter.Name}'.",
                    FieldPath = $"graph.nodes[{node.NodeId}].parameters.{parameter.Name}"
                }));
        }

        foreach (var edge in graph.Edges)
        {
            ValidateGraphEdge(edge, nodeIds, failures);
        }

        ValidateOrchestrationEdges(graph, failures);
        ValidateOrchestrationRules(graph, nodeIds, failures);

        if (nodeIds.Count == graph.Nodes.Count && HasCycle(graph))
        {
            failures.Add(new WorkflowPackageValidationFailure
            {
                Code = "DEPENDENCY_CYCLE",
                Message = "Workflow graph contains a dependency cycle.",
                FieldPath = "graph.edges"
            });
        }

        return failures.Count == 0
            ? WorkflowPackageValidationResult.Success(packageHash)
            : WorkflowPackageValidationResult.Failed(failures, packageHash);
    }

    private static void ValidateOrchestrationEdges(WorkflowGraph graph, List<WorkflowPackageValidationFailure> failures)
    {
        var nonNullEdges = graph.Edges.Where(static edge => edge is not null).ToArray();
        foreach (var pair in nonNullEdges.GroupBy(edge => (edge.SourceNodeId, edge.TargetNodeId)))
        {
            if (pair.Any(edge => edge.Kind == WorkflowEdgeKind.Failure) && pair.Any(edge => edge.Kind != WorkflowEdgeKind.Failure))
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "CONFLICTING_FAILURE_EDGE",
                    Message = $"Failure edge '{pair.Key.SourceNodeId}' to '{pair.Key.TargetNodeId}' cannot also carry data or success control flow.",
                    FieldPath = "graph.edges"
                });
            }
        }
        foreach (var edge in nonNullEdges.Where(edge => !Enum.IsDefined(edge.Kind)
            || edge.Kind == WorkflowEdgeKind.Failure && !string.IsNullOrWhiteSpace(edge.TargetPort)))
        {
            failures.Add(new WorkflowPackageValidationFailure
            {
                Code = "UNSUPPORTED_EDGE",
                Message = $"Edge '{edge.SourceNodeId}' to '{edge.TargetNodeId}' must use a supported kind; Failure edges are control-only and cannot bind a target port.",
                FieldPath = "graph.edges"
            });
        }
    }

    private static void ValidateGraphEdge(
        WorkflowEdge? edge,
        HashSet<string> nodeIds,
        List<WorkflowPackageValidationFailure> failures)
    {
        if (edge is null)
        {
            failures.Add(NullElementFailure("NULL_EDGE", "Every workflow edge must be non-null.", "graph.edges[]"));
            return;
        }

        if (string.IsNullOrWhiteSpace(edge.SourceNodeId))
            failures.Add(NullElementFailure("EMPTY_EDGE_SOURCE", "Workflow edge sourceNodeId is required.", "graph.edges[].sourceNodeId"));
        else if (!nodeIds.Contains(edge.SourceNodeId))
            failures.Add(NullElementFailure("UNKNOWN_EDGE_SOURCE", $"Workflow edge references unknown source node '{edge.SourceNodeId}'.", "graph.edges[].sourceNodeId"));

        if (string.IsNullOrWhiteSpace(edge.TargetNodeId))
            failures.Add(NullElementFailure("EMPTY_EDGE_TARGET", "Workflow edge targetNodeId is required.", "graph.edges[].targetNodeId"));
        else if (!nodeIds.Contains(edge.TargetNodeId))
            failures.Add(NullElementFailure("UNKNOWN_EDGE_TARGET", $"Workflow edge references unknown target node '{edge.TargetNodeId}'.", "graph.edges[].targetNodeId"));

        if (!string.IsNullOrWhiteSpace(edge.SourceNodeId) && string.Equals(edge.SourceNodeId, edge.TargetNodeId, StringComparison.Ordinal))
            failures.Add(NullElementFailure("SELF_EDGE", $"Workflow edge on node '{edge.SourceNodeId}' cannot target the same node.", "graph.edges"));
    }

    private static WorkflowPackageValidationFailure NullElementFailure(string code, string message, string fieldPath)
        => new() { Code = code, Message = message, FieldPath = fieldPath };

    private static void ValidateOrchestrationRules(
        WorkflowGraph graph,
        HashSet<string> nodeIds,
        List<WorkflowPackageValidationFailure> failures)
    {
        var nonNullEdges = graph.Edges.Where(static edge => edge is not null).ToArray();
        var forEachNodeIds = graph.Nodes
            .Where(static node => node is { ForEach: not null } && !string.IsNullOrWhiteSpace(node.NodeId))
            .Select(static node => node.NodeId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
        {
            if (node is not null)
            {
                ValidateNodeOrchestration(node, (nonNullEdges, nodeIds, forEachNodeIds), failures);
            }
        }
    }

    private static void ValidateNodeOrchestration(
        WorkflowNode node,
        (WorkflowEdge[] Edges, HashSet<string> NodeIds, HashSet<string> ForEachNodeIds) context,
        List<WorkflowPackageValidationFailure> failures)
    {
        var dependencies = context.Edges
            .Where(edge => edge.SourceNodeId is not null && edge.TargetNodeId == node.NodeId)
            .Select(edge => edge.SourceNodeId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var executionFailures = WorkflowStepExecutionValidator.Validate(node)
            .Concat(WorkflowStepExecutionValidator.ValidateReferences(node, dependencies, (context.NodeIds, context.ForEachNodeIds)));
        foreach (var failure in executionFailures)
            failures.Add(NullElementFailure("INVALID_EXECUTION_SETTING", $"Node '{node.NodeId}': {failure.Value}", $"graph.nodes[{node.NodeId}].{failure.Key}"));

        if (node.NodeId?.Contains(WorkflowDefinitionExpander.IterationSeparator, StringComparison.Ordinal) == true)
            failures.Add(NullElementFailure("RESERVED_NODE_ID", $"Node id must not contain '{WorkflowDefinitionExpander.IterationSeparator}'.", $"graph.nodes[{node.NodeId}].nodeId"));

        foreach (var edge in context.Edges.Where(edge => edge.Kind == WorkflowEdgeKind.Data
            && edge.TargetNodeId == node.NodeId
            && edge.SourceNodeId is not null
            && context.ForEachNodeIds.Contains(edge.SourceNodeId)
            && !string.IsNullOrWhiteSpace(edge.TargetPort)))
            failures.Add(NullElementFailure("UNSUPPORTED_ITERATION_BINDING", $"Node '{node.NodeId}' cannot bind aggregate output from ForEach node '{edge.SourceNodeId}'.", "graph.edges"));
    }

    private static HashSet<string> WiredInputPorts(WorkflowGraph graph, string nodeId)
        => graph.Edges
            .Where(edge => edge is not null
                && edge.Kind == WorkflowEdgeKind.Data
                && !string.IsNullOrWhiteSpace(edge.TargetPort)
                && string.Equals(edge.TargetNodeId, nodeId, StringComparison.Ordinal))
            .Select(edge => edge.TargetPort!.Trim())
            .ToHashSet(StringComparer.Ordinal);

    private static bool HasCycle(WorkflowGraph graph)
    {
        var adjacency = graph.Nodes
            .Where(static node => node is not null && !string.IsNullOrWhiteSpace(node.NodeId))
            .ToDictionary(
                node => node.NodeId,
                _ => new List<string>(),
                StringComparer.Ordinal);

        var edgeIndex = 0;
        while (edgeIndex < graph.Edges.Count)
        {
            var edge = graph.Edges[edgeIndex];
            if (edge is not null &&
                edge.SourceNodeId is not null &&
                edge.TargetNodeId is not null &&
                adjacency.TryGetValue(edge.SourceNodeId, out var targets) &&
                adjacency.ContainsKey(edge.TargetNodeId))
            {
                targets.Add(edge.TargetNodeId);
            }

            edgeIndex++;
        }

        // Three-colour DFS with an explicit stack over user-submitted graphs: `unvisited`
        // tracks white (never seen) nodes and `active` tracks the grey path. Consulting
        // `unvisited` before descending keeps shared subgraphs (diamond fan-in) at O(V+E)
        // instead of exponential re-traversal, and the explicit stack keeps arbitrarily
        // long chains from overflowing the call stack.
        var unvisited = new HashSet<string>(adjacency.Keys, StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<(string NodeId, int NextChild)>();

        foreach (var root in adjacency.Keys)
        {
            if (!unvisited.Contains(root))
            {
                continue;
            }

            stack.Push((root, 0));
            active.Add(root);

            while (stack.Count > 0)
            {
                var (nodeId, nextChild) = stack.Pop();
                var targets = adjacency[nodeId];

                var descended = false;
                while (nextChild < targets.Count)
                {
                    var target = targets[nextChild++];
                    if (active.Contains(target))
                    {
                        return true; // Back-edge onto the active path: dependency cycle.
                    }

                    if (!unvisited.Contains(target))
                    {
                        continue; // Already fully explored via another path.
                    }

                    stack.Push((nodeId, nextChild));
                    stack.Push((target, 0));
                    active.Add(target);
                    descended = true;
                    break;
                }

                if (!descended)
                {
                    active.Remove(nodeId);
                    unvisited.Remove(nodeId);
                }
            }
        }

        return false;
    }
}

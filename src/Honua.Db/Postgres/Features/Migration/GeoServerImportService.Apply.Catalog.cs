// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoServerImportService
{
    private sealed record WorkspaceCatalogApplyContext
    {
        public required FilteredResources FilteredResources { get; init; }
        public required GeoServerImportRequest Request { get; init; }
        public required MigrationApplyPlanArtifact ApplyPlan { get; init; }
        public required HashSet<string> CollidingServiceNames { get; init; }
    }

    private async Task<IReadOnlyList<MigrationApplyExecutionStepResult>> ApplyWorkspaceCatalogStepsAsync(
        WorkspaceCatalogApplyContext context,
        CancellationToken cancellationToken)
    {
        var filteredResources = context.FilteredResources;
        var request = context.Request;
        var applyPlan = context.ApplyPlan;
        if (filteredResources.Workspaces.Length == 0)
        {
            return [];
        }

        var results = new List<MigrationApplyExecutionStepResult>(filteredResources.Workspaces.Length);
        foreach (var workspace in filteredResources.Workspaces.OrderBy(static w => w.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sourceId = GetWorkspaceId(workspace.Name);
            var targetServiceName = NormalizeCatalogServiceName(workspace.Name);

            // Defensive scoping: even though FilterRequestedResources should
            // already exclude unscoped workspaces, re-check at the write site so a
            // future regression in plan/translator code cannot smuggle a
            // cross-workspace mutation into honua.services.
            if (!IsWorkspaceInScope(filteredResources, workspace.Name))
            {
                Log.WorkspaceWriteRejected(_logger, "workspace", workspace.Name);
                results.Add(CreateOutOfScopeStepResult(
                    sourceId: sourceId,
                    kind: "workspace",
                    targetServiceName: targetServiceName,
                    targetResourceName: workspace.Name,
                    workspaceName: workspace.Name));
                continue;
            }

            if (context.CollidingServiceNames.Contains(targetServiceName))
            {
                results.Add(CreateCatalogServiceCollisionStepResult(
                    CreateWorkspaceCollisionStep(workspace, sourceId, targetServiceName),
                    targetServiceName));
                continue;
            }

            var stepResult = await EnsureCatalogEntryAsync(
                    sourceId: sourceId,
                    kind: "workspace",
                    targetServiceName: targetServiceName,
                    targetResourceName: workspace.Name,
                    description: BuildWorkspaceDescription(workspace, applyPlan),
                    srid: GeoServerCatalogSridResolver.ResolveWorkspaceSrid(filteredResources.Layers, workspace.Name, request.TargetSrid),
                    applyMode: request.ApplyMode,
                    deferredMessage: "Workspace catalog persistence is deferred until applyMode=true and a catalog writer is configured.",
                    cancellationToken)
                .ConfigureAwait(false);
            results.Add(stepResult);
        }

        return results;
    }

    private static bool IsWorkspaceInScope(FilteredResources filteredResources, string? workspaceName)
    {
        if (string.IsNullOrWhiteSpace(workspaceName))
        {
            // Global resources (no owning workspace) are not workspace-scoped and
            // are intentionally allowed through this guard.
            return true;
        }

        return filteredResources.ScopedWorkspaceNames.Contains(workspaceName);
    }

    private static MigrationApplyExecutionStepResult CreateOutOfScopeStepResult(
        string sourceId,
        string kind,
        string targetServiceName,
        string targetResourceName,
        string workspaceName)
    {
        var syntheticStep = new MigrationApplyPlanStep
        {
            Sequence = 0,
            StepId = $"catalog-{kind}:{sourceId}",
            SourceId = sourceId,
            Kind = kind,
            Action = "stage-catalog-entry",
            Disposition = "manual-review",
            TargetServiceName = targetServiceName,
            TargetResourceName = targetResourceName,
            Compatibility = new MigrationCompatibilityAssessment
            {
                Level = "manual-review",
                Reason = "Catalog write rejected by workspace scope guard."
            }
        };

        return CreateExecutionStepResult(
            syntheticStep,
            "manual-review",
            $"Catalog write for {kind} '{sourceId}' rejected: source workspace '{workspaceName}' is outside the requested workspace scope (issue #1098).");
    }

    private sealed record LayerGroupCatalogStepContext
    {
        public required MigrationApplyPlanStep Step { get; init; }
        public required Dictionary<string, GeoServerLayerGroupInfo> LayerGroupsById { get; init; }
        public required GeoServerLayerInfo[] Layers { get; init; }
        public required GeoServerImportRequest Request { get; init; }
        public required HashSet<string> CollidingServiceNames { get; init; }
    }

    private async Task<MigrationApplyExecutionStepResult> ApplyLayerGroupCatalogStepAsync(
        LayerGroupCatalogStepContext context,
        CancellationToken cancellationToken)
    {
        var step = context.Step;
        var layerGroupsById = context.LayerGroupsById;
        var layers = context.Layers;
        var request = context.Request;
        if (!layerGroupsById.TryGetValue(step.SourceId, out var layerGroup))
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "The source layer group was not present in the filtered GeoServer discovery result.");
        }

        // Slice 1 persists a dedicated catalog service per layer-group so each group has
        // a stable, idempotent identity. The translator's TargetServiceName is the
        // GeoServer-wide service identity, which is not unique per group; we synthesize
        // a workspace-qualified name instead.
        var targetServiceName = GetLayerGroupTargetServiceName(layerGroup);
        if (context.CollidingServiceNames.Contains(targetServiceName))
        {
            return CreateCatalogServiceCollisionStepResult(step, targetServiceName);
        }

        var description = BuildLayerGroupDescription(layerGroup);

        return await EnsureCatalogEntryFromStepAsync(
                step,
                targetServiceName,
                description,
                srid: GeoServerCatalogSridResolver.ResolveLayerGroupSrid(layerGroup, layers, request.TargetSrid),
                applyMode: request.ApplyMode,
                deferredMessage: "Layer-group catalog persistence is deferred until applyMode=true and a catalog writer is configured; layer membership and rendering remain manual review.",
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static string GetLayerGroupTargetServiceName(GeoServerLayerGroupInfo layerGroup)
        => NormalizeCatalogServiceName(
            string.IsNullOrWhiteSpace(layerGroup.WorkspaceName)
                ? $"layergroup-{layerGroup.Name}"
                : $"{layerGroup.WorkspaceName}-{layerGroup.Name}");

    private static HashSet<string> FindCollidingCatalogServiceNames(FilteredResources filteredResources)
    {
        var entries = filteredResources.Workspaces
            .Where(w => IsWorkspaceInScope(filteredResources, w.Name))
            .Select(static w => (SourceId: GetWorkspaceId(w.Name), ServiceName: NormalizeCatalogServiceName(w.Name)))
            .Concat(filteredResources.LayerGroups
                .Where(g => IsWorkspaceInScope(filteredResources, g.WorkspaceName))
                .Select(static g => (SourceId: GetLayerGroupId(g), ServiceName: GetLayerGroupTargetServiceName(g))));

        return entries
            .GroupBy(static entry => entry.ServiceName, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Select(static entry => entry.SourceId).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(static group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static MigrationApplyPlanStep CreateWorkspaceCollisionStep(
        GeoServerWorkspaceInfo workspace,
        string sourceId,
        string targetServiceName)
        => new()
        {
            Sequence = 0,
            StepId = $"catalog-workspace:{sourceId}",
            SourceId = sourceId,
            Kind = "workspace",
            Action = "stage-catalog-entry",
            Disposition = "manual-review",
            TargetServiceName = targetServiceName,
            TargetResourceName = workspace.Name,
            Compatibility = new MigrationCompatibilityAssessment
            {
                Level = "manual-review",
                Reason = $"Catalog service name '{targetServiceName}' collides with another source item in this run."
            }
        };

    private static MigrationApplyExecutionStepResult CreateCatalogServiceCollisionStepResult(
        MigrationApplyPlanStep step,
        string targetServiceName)
        => CreateExecutionStepResult(
            step with { TargetServiceName = targetServiceName },
            "manual-review",
            $"Catalog service name '{targetServiceName}' collides with another source item in this run; resolve the name collision before applying.");

    private async Task<MigrationApplyExecutionStepResult> EnsureCatalogEntryAsync(
        string sourceId,
        string kind,
        string targetServiceName,
        string targetResourceName,
        string description,
        int srid,
        bool applyMode,
        string deferredMessage,
        CancellationToken cancellationToken)
    {
        var syntheticStep = new MigrationApplyPlanStep
        {
            Sequence = 0,
            StepId = $"catalog-{kind}:{sourceId}",
            SourceId = sourceId,
            Kind = kind,
            Action = "stage-catalog-entry",
            Disposition = "ready",
            TargetServiceName = targetServiceName,
            TargetResourceName = targetResourceName,
            Compatibility = new MigrationCompatibilityAssessment
            {
                Level = "compatible",
                Reason = $"GeoServer {kind} is staged as an idempotent Honua catalog service entry by the apply slice."
            }
        };

        return await EnsureCatalogEntryFromStepAsync(
                syntheticStep,
                targetServiceName,
                description,
                srid,
                applyMode,
                deferredMessage,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<MigrationApplyExecutionStepResult> EnsureCatalogEntryFromStepAsync(
        MigrationApplyPlanStep step,
        string targetServiceName,
        string description,
        int srid,
        bool applyMode,
        string deferredMessage,
        CancellationToken cancellationToken)
    {
        if (!applyMode || _catalogWriter == null)
        {
            return CreateExecutionStepResult(step, "manual-review", deferredMessage);
        }

        try
        {
            var outcome = await _catalogWriter.EnsureCatalogServiceAsync(
                    _connectionProvider.GetConnectionString(),
                    new MigrationCatalogServiceRequest
                    {
                        ServiceName = targetServiceName,
                        Description = description,
                        Srid = srid,
                        EntryKind = step.Kind
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            return outcome switch
            {
                MigrationCatalogWriteOutcome.Created => CreateExecutionStepResult(
                    step,
                    "applied",
                    $"Created Honua catalog service '{targetServiceName}' for GeoServer {step.Kind} '{step.SourceId}'."),
                MigrationCatalogWriteOutcome.AlreadyExists => CreateExecutionStepResult(
                    step,
                    "already-applied",
                    $"Honua catalog service '{targetServiceName}' already exists; idempotent re-apply made no changes."),
                _ => CreateExecutionStepResult(step, "manual-review", "Catalog writer returned an unexpected outcome.")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ApplyStepFailed(_logger, step.Kind, step.SourceId, ex);
            return CreateExecutionStepResult(
                step,
                "failed",
                $"The catalog apply step for {step.Kind} '{step.SourceId}' failed unexpectedly and requires operator review.");
        }
    }
}

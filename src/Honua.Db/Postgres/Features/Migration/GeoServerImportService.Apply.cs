// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoServerImportService
{
    private async Task<MigrationApplyPlanArtifact> CreateApplyPlanAsync(
        GeoServerServiceInfo serviceInfo,
        FilteredResources filteredResources,
        GeoServerImportRequest request,
        CancellationToken cancellationToken)
    {
        var filteredServiceInfo = CreateFilteredServiceInfoForPlan(serviceInfo, filteredResources);
        var inventory = await BuildInventoryArtifactAsync(
                filteredServiceInfo,
                request.Username,
                request.Password,
                request.ImportStyles,
                cancellationToken)
            .ConfigureAwait(false);
        var manifest = MigrationManifestTranslator.Translate(
            inventory,
            new MigrationManifestTranslationOptions
            {
                TargetServiceName = serviceInfo.GlobalSettings?.Title ?? "geoserver-import"
            });

        var plan = MigrationApplyPlanBuilder.Build(manifest);
        return EnrichApplyPlan(plan, serviceInfo, filteredResources);
    }

    private static GeoServerServiceInfo CreateFilteredServiceInfoForPlan(
        GeoServerServiceInfo serviceInfo,
        FilteredResources filteredResources)
    {
        var coverageStores = serviceInfo.CoverageStores
            .Where(store => filteredResources.Layers.Any(layer =>
                string.Equals(layer.WorkspaceName, store.WorkspaceName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(layer.CoverageStoreName, store.Name, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        return serviceInfo with
        {
            Workspaces = filteredResources.Workspaces,
            DataStores = filteredResources.DataStores,
            CoverageStores = coverageStores,
            Layers = filteredResources.Layers,
            LayerGroups = filteredResources.LayerGroups,
            Styles = filteredResources.Styles
        };
    }

    private async Task<MigrationApplyExecutionArtifact> ExecuteApplyPlanAsync(
        FilteredResources filteredResources,
        GeoServerImportRequest request,
        MigrationApplyPlanArtifact applyPlan,
        GeoServerImportProgress currentProgress,
        IProgress<GeoServerImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var stepResults = new List<MigrationApplyExecutionStepResult>(applyPlan.Steps.Length);
        var layersById = filteredResources.Layers.ToDictionary(GetLayerId, StringComparer.Ordinal);
        var dataStoresByKey = filteredResources.DataStores.ToLookup(
            static store => GetStoreKey(store.WorkspaceName, store.Name),
            StringComparer.OrdinalIgnoreCase);
        var layerGroupsById = filteredResources.LayerGroups.ToDictionary(GetLayerGroupId, StringComparer.Ordinal);
        // Slice 3: style steps come out of the apply-plan builder with
        // Kind="style" and SourceId=GetStyleId(style). Build a lookup so the
        // apply path can resolve the underlying GeoServerStyleInfo (and its
        // SLD body) without re-running discovery.
        var stylesById = filteredResources.Styles.ToDictionary(GetStyleId, StringComparer.Ordinal);
        var publishedLayerIdsBySourceId = new Dictionary<string, int>(StringComparer.Ordinal);
        var collidingServiceNames = FindCollidingCatalogServiceNames(filteredResources);

        // Slice 1: apply workspace-level catalog entries first so that any subsequent
        // layer-group / layer apply can reference them. These records are deterministic
        // and idempotent — re-running the same manifest does not create duplicates.
        var workspaceStepResults = await ApplyWorkspaceCatalogStepsAsync(
                new WorkspaceCatalogApplyContext
                {
                    FilteredResources = filteredResources,
                    Request = request,
                    ApplyPlan = applyPlan,
                    CollidingServiceNames = collidingServiceNames
                },
                cancellationToken)
            .ConfigureAwait(false);
        stepResults.AddRange(workspaceStepResults);

        // Slice 2: apply data-source / data-store entries before per-layer steps so
        // each layer can reference an applied data source. Idempotent via PK on
        // (source_kind, source_id) in honua.migration_data_sources.
        var dataSourceStepResults = await ApplyDataSourceStepsAsync(
                filteredResources,
                request,
                applyPlan,
                cancellationToken)
            .ConfigureAwait(false);
        stepResults.AddRange(dataSourceStepResults);

        var stepScope = new ApplyStepScope
        {
            FilteredResources = filteredResources,
            Request = request,
            LayersById = layersById,
            DataStoresByKey = dataStoresByKey,
            LayerGroupsById = layerGroupsById,
            PublishedLayerIdsBySourceId = publishedLayerIdsBySourceId,
            CollidingServiceNames = collidingServiceNames
        };
        var orderedSteps = applyPlan.Steps.OrderBy(static item => item.Sequence).ToArray();
        var processedPlanSteps = 0;
        var totalPlanSteps = applyPlan.Summary.TotalStepCount;
        foreach (var step in orderedSteps.Where(static item => !string.Equals(item.Kind, "style", StringComparison.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stepResult = await ExecuteApplyStepAsync(step, stepScope, cancellationToken).ConfigureAwait(false);
            stepResults.Add(stepResult);
            if (stepResult.HonuaLayerId is { } targetLayerId && string.Equals(step.Kind, "layer", StringComparison.Ordinal))
            {
                publishedLayerIdsBySourceId[step.SourceId] = targetLayerId;
            }

            progress?.Report(BuildApplyStepProgress(currentProgress, ++processedPlanSteps, totalPlanSteps));
        }

        // Style application depends on the canonical layer ids returned by publication.
        // Execute these steps last even when the manifest interleaves them with layers.
        foreach (var step in orderedSteps.Where(static item => string.Equals(item.Kind, "style", StringComparison.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stepResult = await ApplyStyleCatalogStepAsync(
                    step,
                    stylesById,
                    publishedLayerIdsBySourceId,
                    filteredResources,
                    applyPlan,
                    request,
                    cancellationToken)
                .ConfigureAwait(false);
            stepResults.Add(stepResult);

            progress?.Report(BuildApplyStepProgress(currentProgress, ++processedPlanSteps, totalPlanSteps));
        }

        var summary = new MigrationApplyExecutionSummary
        {
            TotalStepCount = stepResults.Count,
            AppliedStepCount = stepResults.Count(static result => result.Outcome == "applied"),
            AlreadyAppliedStepCount = stepResults.Count(static result => result.Outcome == "already-applied"),
            ManualReviewStepCount = stepResults.Count(static result => result.Outcome == "manual-review"),
            UnsupportedStepCount = stepResults.Count(static result => result.Outcome == "unsupported"),
            FailedStepCount = stepResults.Count(static result => result.Outcome == "failed")
        };

        return new MigrationApplyExecutionArtifact
        {
            SourceKind = applyPlan.SourceKind,
            Source = applyPlan.Source,
            PlanFingerprint = applyPlan.PlanFingerprint,
            ReplayToken = applyPlan.ReplayToken,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.UtcNow,
            Summary = summary,
            StepResults = stepResults.ToArray()
        };
    }

    private static GeoServerImportProgress BuildApplyStepProgress(
        GeoServerImportProgress currentProgress,
        int processedPlanSteps,
        int totalPlanSteps)
        => currentProgress with
        {
            Status = GeoServerImportStatus.Validating,
            ResourcesProcessed = processedPlanSteps,
            EstimatedTotalResources = totalPlanSteps,
            CurrentPhase = $"Processed GeoServer migration step {processedPlanSteps} of {totalPlanSteps}"
        };

    private static GeoServerDataStoreInfo? ResolveDataStore(
        ILookup<string, GeoServerDataStoreInfo> storesByKey,
        string workspaceName,
        string dataStoreName)
    {
        var candidates = storesByKey[GetStoreKey(workspaceName, dataStoreName)];
        return candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.WorkspaceName, workspaceName, StringComparison.Ordinal) &&
                string.Equals(candidate.Name, dataStoreName, StringComparison.Ordinal))
            ?? candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, dataStoreName, StringComparison.Ordinal))
            ?? candidates.FirstOrDefault();
    }

    // What every layer and layer-group step of one apply run reads. PublishedLayerIdsBySourceId fills as layers publish.
    private sealed record ApplyStepScope
    {
        public required FilteredResources FilteredResources { get; init; }
        public required GeoServerImportRequest Request { get; init; }
        public required Dictionary<string, GeoServerLayerInfo> LayersById { get; init; }
        public required ILookup<string, GeoServerDataStoreInfo> DataStoresByKey { get; init; }
        public required Dictionary<string, GeoServerLayerGroupInfo> LayerGroupsById { get; init; }
        public required Dictionary<string, int> PublishedLayerIdsBySourceId { get; init; }
        public required HashSet<string> CollidingServiceNames { get; init; }
    }

    private readonly record struct LayerCatalogTarget(string Schema, string Table);
}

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
    private sealed record DataSourceApplyContext(
        FilteredResources FilteredResources,
        GeoServerImportRequest Request,
        MigrationApplyPlanArtifact ApplyPlan);

    private async Task<IReadOnlyList<MigrationApplyExecutionStepResult>> ApplyDataSourceStepsAsync(
        FilteredResources filteredResources,
        GeoServerImportRequest request,
        MigrationApplyPlanArtifact applyPlan,
        CancellationToken cancellationToken)
    {
        if (filteredResources.DataStores.Length == 0)
        {
            return [];
        }

        var context = new DataSourceApplyContext(filteredResources, request, applyPlan);
        var results = new List<MigrationApplyExecutionStepResult>(filteredResources.DataStores.Length);
        foreach (var dataStore in filteredResources.DataStores.OrderBy(static ds => GetDataStoreId(ds.WorkspaceName, ds.Name), StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await ApplyDataSourceStepAsync(dataStore, context, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    private sealed record DataSourcePersistenceTarget(
        GeoServerDataStoreInfo DataStore,
        MigrationApplyPlanStep Step,
        string SourceKind);

    private async Task<MigrationApplyExecutionStepResult> ApplyDataSourceStepAsync(
        GeoServerDataStoreInfo dataStore,
        DataSourceApplyContext context,
        CancellationToken cancellationToken)
    {
        var sourceId = GetDataStoreId(dataStore.WorkspaceName, dataStore.Name);
        var targetServiceName = NormalizeCatalogServiceName(
            string.IsNullOrWhiteSpace(dataStore.WorkspaceName)
                ? $"datastore-{dataStore.Name}"
                : $"{dataStore.WorkspaceName}-{dataStore.Name}");

        if (!IsWorkspaceInScope(context.FilteredResources, dataStore.WorkspaceName))
        {
            Log.WorkspaceWriteRejected(_logger, "datastore", dataStore.WorkspaceName);
            return CreateOutOfScopeStepResult(
                sourceId: sourceId,
                kind: "datastore",
                targetServiceName: targetServiceName,
                targetResourceName: dataStore.Name,
                workspaceName: dataStore.WorkspaceName);
        }

        var syntheticStep = BuildDataSourceSyntheticStep(dataStore, sourceId, targetServiceName);
        if (!context.Request.ApplyMode || _catalogWriter == null)
        {
            return CreateExecutionStepResult(
                syntheticStep,
                "manual-review",
                "Data-source persistence is deferred until applyMode=true and a catalog writer is configured.");
        }

        var target = new DataSourcePersistenceTarget(dataStore, syntheticStep, context.ApplyPlan.SourceKind);
        return await PersistDataSourceStepAsync(target, cancellationToken).ConfigureAwait(false);
    }

    private static MigrationApplyPlanStep BuildDataSourceSyntheticStep(
        GeoServerDataStoreInfo dataStore,
        string sourceId,
        string targetServiceName)
        => new()
        {
            Sequence = 0,
            StepId = $"datasource:{sourceId}",
            SourceId = sourceId,
            Kind = "datastore",
            Action = "apply-data-source",
            Disposition = "ready",
            TargetServiceName = targetServiceName,
            TargetResourceName = dataStore.Name,
            Compatibility = new MigrationCompatibilityAssessment
            {
                Level = "compatible",
                Reason = "GeoServer data store is staged as an idempotent honua.migration_data_sources row."
            }
        };

    private async Task<MigrationApplyExecutionStepResult> PersistDataSourceStepAsync(
        DataSourcePersistenceTarget target,
        CancellationToken cancellationToken)
    {
        var dataStore = target.DataStore;
        var syntheticStep = target.Step;
        var dataSourceType = ResolveDataSourceType(dataStore);
        try
        {
            var outcome = await _catalogWriter!.EnsureDataSourceAsync(
                    _connectionProvider.GetConnectionString(),
                    new MigrationDataSourceRequest
                    {
                        SourceKind = target.SourceKind,
                        SourceId = syntheticStep.SourceId,
                        DataSourceType = dataSourceType,
                        WorkspaceName = dataStore.WorkspaceName,
                        DisplayName = dataStore.Name,
                        ConnectionSummary = BuildDataSourceConnectionSummary(dataStore)
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            return MapDataSourceWriteOutcome(syntheticStep, dataSourceType, outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ApplyStepFailed(_logger, "data-source", syntheticStep.SourceId, ex);
            return CreateExecutionStepResult(
                syntheticStep,
                "failed",
                $"Data-source apply for '{syntheticStep.SourceId}' failed unexpectedly and requires operator review.");
        }
    }

    private static MigrationApplyExecutionStepResult MapDataSourceWriteOutcome(
        MigrationApplyPlanStep syntheticStep,
        string dataSourceType,
        MigrationCatalogWriteOutcome outcome)
        => outcome switch
        {
            MigrationCatalogWriteOutcome.Created => CreateExecutionStepResult(
                syntheticStep,
                "applied",
                $"Applied {dataSourceType} data source '{syntheticStep.SourceId}' to honua.migration_data_sources."),
            MigrationCatalogWriteOutcome.AlreadyExists => CreateExecutionStepResult(
                syntheticStep,
                "already-applied",
                $"Data source '{syntheticStep.SourceId}' already present; idempotent re-apply made no changes."),
            _ => CreateExecutionStepResult(syntheticStep, "manual-review", "Catalog writer returned an unexpected outcome.")
        };

    private static bool IsDataStoreNeededForLayers(
        GeoServerDataStoreInfo dataStore,
        GeoServerLayerInfo[] layers,
        HashSet<string> scopedWorkspaceNames)
    {
        if (!string.IsNullOrWhiteSpace(dataStore.WorkspaceName) &&
            !scopedWorkspaceNames.Contains(dataStore.WorkspaceName))
        {
            return false;
        }

        return layers.Any(layer =>
            !string.IsNullOrWhiteSpace(layer.DataStoreName) &&
            string.Equals(layer.DataStoreName, dataStore.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(dataStore.WorkspaceName) ||
             string.Equals(layer.WorkspaceName, dataStore.WorkspaceName, StringComparison.OrdinalIgnoreCase)));
    }

    private static string ResolveDataSourceType(GeoServerDataStoreInfo dataStore)
    {
        if (!string.IsNullOrWhiteSpace(dataStore.Type))
        {
            return dataStore.Type;
        }

        if (dataStore.ConnectionParameters.TryGetValue("dbtype", out var dbTypeValue) &&
            dbTypeValue is string dbType &&
            !string.IsNullOrWhiteSpace(dbType))
        {
            return dbType;
        }

        return "unknown";
    }

    private static string BuildDataSourceConnectionSummary(GeoServerDataStoreInfo dataStore)
    {
        var host = TryGetStringParameter(dataStore.ConnectionParameters, "host");
        var database = TryGetStringParameter(dataStore.ConnectionParameters, "database");
        var schema = TryGetStringParameter(dataStore.ConnectionParameters, "schema");
        var path = TryGetStringParameter(dataStore.ConnectionParameters, "url")
            ?? TryGetStringParameter(dataStore.ConnectionParameters, "directory");

        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(host))
        {
            parts.Add($"host={host}");
        }
        if (!string.IsNullOrWhiteSpace(database))
        {
            parts.Add($"database={database}");
        }
        if (!string.IsNullOrWhiteSpace(schema))
        {
            parts.Add($"schema={schema}");
        }
        if (!string.IsNullOrWhiteSpace(path))
        {
            parts.Add($"path={path}");
        }
        return string.Join(";", parts);
    }
}

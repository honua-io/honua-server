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

        var results = new List<MigrationApplyExecutionStepResult>(filteredResources.DataStores.Length);
        foreach (var dataStore in filteredResources.DataStores.OrderBy(static ds => GetDataStoreId(ds.WorkspaceName, ds.Name), StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sourceId = GetDataStoreId(dataStore.WorkspaceName, dataStore.Name);
            var targetServiceName = NormalizeCatalogServiceName(
                string.IsNullOrWhiteSpace(dataStore.WorkspaceName)
                    ? $"datastore-{dataStore.Name}"
                    : $"{dataStore.WorkspaceName}-{dataStore.Name}");

            if (!IsWorkspaceInScope(filteredResources, dataStore.WorkspaceName))
            {
                Log.WorkspaceWriteRejected(_logger, "datastore", dataStore.WorkspaceName);
                results.Add(CreateOutOfScopeStepResult(
                    sourceId: sourceId,
                    kind: "datastore",
                    targetServiceName: targetServiceName,
                    targetResourceName: dataStore.Name,
                    workspaceName: dataStore.WorkspaceName));
                continue;
            }

            var syntheticStep = new MigrationApplyPlanStep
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

            if (!request.ApplyMode || _catalogWriter == null)
            {
                results.Add(CreateExecutionStepResult(
                    syntheticStep,
                    "manual-review",
                    "Data-source persistence is deferred until applyMode=true and a catalog writer is configured."));
                continue;
            }

            var dataSourceType = ResolveDataSourceType(dataStore);
            try
            {
                var outcome = await _catalogWriter.EnsureDataSourceAsync(
                        _connectionProvider.GetConnectionString(),
                        new MigrationDataSourceRequest
                        {
                            SourceKind = applyPlan.SourceKind,
                            SourceId = sourceId,
                            DataSourceType = dataSourceType,
                            WorkspaceName = dataStore.WorkspaceName,
                            DisplayName = dataStore.Name,
                            ConnectionSummary = BuildDataSourceConnectionSummary(dataStore)
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                var stepResult = outcome switch
                {
                    MigrationCatalogWriteOutcome.Created => CreateExecutionStepResult(
                        syntheticStep,
                        "applied",
                        $"Applied {dataSourceType} data source '{sourceId}' to honua.migration_data_sources."),
                    MigrationCatalogWriteOutcome.AlreadyExists => CreateExecutionStepResult(
                        syntheticStep,
                        "already-applied",
                        $"Data source '{sourceId}' already present; idempotent re-apply made no changes."),
                    _ => CreateExecutionStepResult(syntheticStep, "manual-review", "Catalog writer returned an unexpected outcome.")
                };
                results.Add(stepResult);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.ApplyStepFailed(_logger, "data-source", sourceId, ex);
                results.Add(CreateExecutionStepResult(
                    syntheticStep,
                    "failed",
                    $"Data-source apply for '{sourceId}' failed unexpectedly and requires operator review."));
            }
        }

        return results;
    }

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

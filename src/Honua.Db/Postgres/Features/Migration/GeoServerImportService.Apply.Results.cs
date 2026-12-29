// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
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
    // A table publishes one catalog layer, so each source layer copies into its own table. The name
    // depends only on the layer and its source table, never on which other layers the run selected,
    // so a later run finds the same copy.
    private static string BuildFeatureCopyTargetTable(LayerCatalogTarget sourceTarget, string layerSourceId)
    {
        var sourceTable = string.Equals(sourceTarget.Schema, "public", StringComparison.OrdinalIgnoreCase)
            ? sourceTarget.Table.ToLowerInvariant()
            : $"{sourceTarget.Schema}_{sourceTarget.Table}".ToLowerInvariant();
        var identity = $"{sourceTarget.Schema}\n{sourceTarget.Table}\n{layerSourceId}";
        var hash = Convert
            .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, FeatureCopyTargetHashByteLength))
            .ToLowerInvariant();
        var prefixLength = Math.Min(sourceTable.Length, PostgresIdentifierMaxLength - hash.Length - 1);
        return $"{sourceTable[..prefixLength]}_{hash}";
    }

    private static string NormalizeCatalogServiceName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "geoserver-import";
        }

        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
            else if (ch is ' ' or '-' or '_' or '.' or ':' or '/' && builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var normalized = builder.ToString().Trim('-');
        return normalized.Length == 0 ? "geoserver-import" : normalized;
    }

    private static string BuildWorkspaceDescription(
        GeoServerWorkspaceInfo workspace,
        MigrationApplyPlanArtifact applyPlan)
    {
        var summary = !string.IsNullOrWhiteSpace(workspace.Description)
            ? workspace.Description
            : $"GeoServer workspace '{workspace.Name}' staged by Honua migration apply slice 1.";
        return $"{summary} (source: {applyPlan.SourceKind})";
    }

    private static string BuildLayerGroupDescription(GeoServerLayerGroupInfo layerGroup)
    {
        var title = !string.IsNullOrWhiteSpace(layerGroup.Title) ? layerGroup.Title : layerGroup.Name;
        var workspaceQualifier = string.IsNullOrWhiteSpace(layerGroup.WorkspaceName)
            ? "global"
            : layerGroup.WorkspaceName;
        var description = !string.IsNullOrWhiteSpace(layerGroup.Abstract)
            ? layerGroup.Abstract
            : $"GeoServer layer group '{title}' in workspace '{workspaceQualifier}' staged by Honua migration apply slice 1.";
        return description;
    }

    private static MigrationApplyExecutionStepResult CreateExecutionStepResult(
        MigrationApplyPlanStep step,
        string outcome,
        string message,
        int? honuaLayerId = null)
        => new()
        {
            StepId = step.StepId,
            SourceId = step.SourceId,
            Kind = step.Kind,
            Action = step.Action,
            Disposition = step.Disposition,
            Outcome = outcome,
            Message = message,
            TargetServiceName = step.TargetServiceName,
            TargetResourceName = step.TargetResourceName,
            HonuaLayerId = honuaLayerId,
            ReviewCodes = step.ReviewCodes
        };

    // A ready layer the publisher was asked to publish and refused: the run cannot report success.
    private static MigrationApplyExecutionStepResult CreateUnpublishedLayerResult(MigrationApplyPlanStep step, string message)
        => CreateExecutionStepResult(step, "manual-review", message) with
        {
            ReviewCodes = [.. step.ReviewCodes, LayerNotPublishedReviewCode]
        };

    private static bool IsPostGisDataStore(GeoServerDataStoreInfo dataStore)
        => string.Equals(dataStore.Type, "PostGIS", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(dataStore.Type, "PostgreSQL", StringComparison.OrdinalIgnoreCase) ||
           (dataStore.ConnectionParameters.TryGetValue("dbtype", out var dbTypeValue) &&
            dbTypeValue is string dbType &&
            (string.Equals(dbType, "postgis", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(dbType, "postgres", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(dbType, "postgresql", StringComparison.OrdinalIgnoreCase)));

    private static string GetStoreKey(string workspaceName, string storeName)
        => $"{workspaceName}:{storeName}";

    private static bool TryResolveCatalogTarget(
        GeoServerLayerInfo layer,
        GeoServerDataStoreInfo dataStore,
        out LayerCatalogTarget target,
        out string error)
    {
        var schema = TryGetStringParameter(dataStore.ConnectionParameters, "schema") ?? "public";
        var table = string.IsNullOrWhiteSpace(layer.NativeName) ? layer.Name : layer.NativeName.Trim();

        if (TrySplitQualifiedTable(table, out var qualifiedSchema, out var qualifiedTable))
        {
            schema = qualifiedSchema;
            table = qualifiedTable;
        }

        if (!IsSafeIdentifier(schema) || !IsSafeIdentifier(table))
        {
            target = default;
            error = "The GeoServer native table name cannot be safely mapped to a target Honua catalog table.";
            return false;
        }

        target = new LayerCatalogTarget(schema, table);
        error = string.Empty;
        return true;
    }

    private static bool TrySplitQualifiedTable(string table, out string schema, out string tableName)
    {
        schema = string.Empty;
        tableName = string.Empty;

        var separatorIndex = table.IndexOf('.', StringComparison.Ordinal);
        if (separatorIndex <= 0 || separatorIndex >= table.Length - 1)
        {
            return false;
        }

        if (table.IndexOf('.', separatorIndex + 1) >= 0)
        {
            return false;
        }

        schema = table[..separatorIndex].Trim('"');
        tableName = table[(separatorIndex + 1)..].Trim('"');
        return true;
    }

    private static string? TryGetStringParameter(IReadOnlyDictionary<string, object> parameters, string key)
        => parameters.TryGetValue(key, out var value) && value is string text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    private static bool IsSafeIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        return identifier.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');
    }

    private static int? ResolveSrid(string? srs)
        => GeoServerCatalogSridResolver.ResolveSrid(srs);

    private static List<string> BuildApplyPlanWarnings(
        MigrationApplyPlanArtifact applyPlan,
        MigrationApplyExecutionArtifact applyExecution)
    {
        var warnings = new List<string>
        {
            "Non-dry-run GeoServer import generated a deterministic apply plan. Catalog mutation includes idempotent persistence of workspace and layer-group catalog entries, idempotent data-source registration and feature data copy for PostGIS sources, idempotent publication of PostGIS-backed layers, and idempotent persistence of style entries with structured SLD conversion diagnostics; WMS/WFS/WMTS service exposure changes remain explicit review records. Styles whose conversion diagnostics report errors are persisted with manual-review disposition — do not claim perfect SLD visual parity for those entries."
        };

        if (applyExecution.Summary.ManualReviewStepCount > 0)
        {
            warnings.Add($"{applyExecution.Summary.ManualReviewStepCount} apply execution steps require manual review before they can be considered applied.");
        }

        if (applyExecution.Summary.UnsupportedStepCount > 0 || applyPlan.Summary.UnsupportedItemCount > 0)
        {
            warnings.Add($"{Math.Max(applyExecution.Summary.UnsupportedStepCount, applyPlan.Summary.UnsupportedItemCount)} source items are unsupported by the current GeoServer apply path.");
        }

        if (applyExecution.Summary.AlreadyAppliedStepCount > 0)
        {
            warnings.Add($"{applyExecution.Summary.AlreadyAppliedStepCount} apply execution steps were already present in the target catalog and were treated as idempotent replays.");
        }

        if (applyExecution.Summary.FailedStepCount > 0)
        {
            warnings.Add($"{applyExecution.Summary.FailedStepCount} apply execution steps failed unexpectedly and require operator review.");
        }

        return warnings;
    }

    private static string BuildApplyFailureMessage(ApplyFlowOutcome outcome)
    {
        var problems = new List<string>(2);
        if (outcome.ApplyExecution.Summary.FailedStepCount > 0)
        {
            problems.Add($"{outcome.ApplyExecution.Summary.FailedStepCount} GeoServer apply execution step(s) failed unexpectedly");
        }

        if (outcome.UnpublishedLayerCount > 0)
        {
            problems.Add($"{outcome.UnpublishedLayerCount} ready GeoServer layer(s) were not published");
        }

        return $"{string.Join("; ", problems)}; inspect apply execution evidence before retrying.";
    }

    private static MigrationRunMetricsArtifact BuildRunMetricsArtifact(
        MigrationRunMetricsRecorder recorder,
        GeoServerServiceInfo serviceInfo,
        string? runId,
        string measurementScope)
    {
        var sourceIdentity = new MigrationSourceIdentity
        {
            DisplayName = serviceInfo.GlobalSettings?.Title ?? "GeoServer",
            BaseUrl = serviceInfo.GeoServerRestUrl,
            Product = "GeoServer",
            Version = serviceInfo.Version,
            Build = serviceInfo.GitRevision ?? serviceInfo.BuildTimestamp,
            ServiceType = "REST"
        };

        return recorder.Build(
            sourceKind: "geoserver-rest",
            sourceFamily: MigrationCostPerformanceSourceFamilies.GeoServerRest,
            source: sourceIdentity,
            measurementScope: measurementScope,
            runId: runId);
    }

    private void EmitRunMetrics(MigrationRunMetricsArtifact metrics)
    {
        Log.MigrationRunMetricsEmitted(
            _logger,
            metrics.SourceKind,
            metrics.SourceFamily,
            metrics.Totals.DurationMilliseconds ?? 0,
            metrics.Totals.SourceRequestCount ?? 0,
            metrics.Totals.ResourceCount ?? 0,
            metrics.Phases.Length);
    }

    private static GeoServerImportResult CreateApplyPlanResult(
        GeoServerServiceInfo serviceInfo,
        MigrationApplyPlanArtifact applyPlan,
        MigrationApplyExecutionArtifact applyExecution,
        GeoServerImportRequest request,
        TimeSpan duration,
        List<string> warnings)
        => GeoServerImportResult.CreateSuccess(
                request.GeoServerRestUrl,
                request.TargetHonuaUrl,
                sourceGeoServerVersion: serviceInfo.Version,
                duration: duration,
                warnings: warnings)
            with
        {
            ResourcesPlanned = applyPlan.Summary.TotalStepCount,
            ResourcesApplied = applyExecution.Summary.AppliedStepCount,
            ResourcesAlreadyApplied = applyExecution.Summary.AlreadyAppliedStepCount,
            ResourcesManualReview = applyExecution.Summary.ManualReviewStepCount,
            ResourcesUnsupported = applyExecution.Summary.UnsupportedStepCount,
            ApplyPlan = applyPlan,
            ApplyExecution = applyExecution
        };

    private sealed record DryRunLayerNotesContext
    {
        public required ILookup<string, GeoServerDataStoreInfo> DataStoresByKey { get; init; }
        public required Dictionary<string, MigrationApplyPlanStep> StepsBySourceId { get; init; }
        public required ILookup<string, MigrationManifestReviewItem> SourceReview { get; init; }
        public required ILookup<string, MigrationManifestReviewItem> ManualReviewBySourceId { get; init; }
        public required ILookup<string, MigrationManifestUnsupportedItem> UnsupportedBySourceId { get; init; }
    }

    private static DryRunLayerNotesContext BuildDryRunLayerNotesContext(
        FilteredResources resources,
        MigrationApplyPlanArtifact dryRunPlan)
        => new()
        {
            DataStoresByKey = resources.DataStores.ToLookup(
                static store => GetStoreKey(store.WorkspaceName, store.Name),
                StringComparer.OrdinalIgnoreCase),
            StepsBySourceId = dryRunPlan.Steps.ToDictionary(static step => step.SourceId, StringComparer.Ordinal),
            SourceReview = resources.SourceReview,
            ManualReviewBySourceId = dryRunPlan.ManualReviewItems.ToLookup(static item => item.SourceId, StringComparer.Ordinal),
            UnsupportedBySourceId = dryRunPlan.UnsupportedItems.ToLookup(static item => item.SourceId, StringComparer.Ordinal)
        };

    private static string DescribeDryRunLayerNotes(GeoServerLayerInfo layer, DryRunLayerNotesContext ctx)
    {
        var layerId = GetLayerId(layer);
        if (ctx.StepsBySourceId.TryGetValue(layerId, out var step))
        {
            if (string.Equals(step.Disposition, "unsupported", StringComparison.Ordinal))
            {
                var reasons = JoinReasons(ctx.UnsupportedBySourceId[layerId].Select(static item => item.Reason), step.Compatibility.Reason);
                return reasons.Length > 0 ? $"Would be unsupported. {reasons}" : "Would be unsupported.";
            }

            if (string.Equals(step.Disposition, "manual-review", StringComparison.Ordinal))
            {
                var reasons = JoinReasons(
                    ctx.SourceReview[layerId].Concat(ctx.ManualReviewBySourceId[layerId]).Select(static item => item.Reason),
                    step.Compatibility.Reason);
                return reasons.Length > 0 ? $"Would need manual review. {reasons}" : "Would need manual review.";
            }
        }

        if (string.IsNullOrWhiteSpace(layer.DataStoreName))
        {
            return "Would need manual review. The source layer is not backed by a GeoServer feature datastore; raster and virtual layers are not applied by this slice.";
        }

        var dataStore = ResolveDataStore(ctx.DataStoresByKey, layer.WorkspaceName, layer.DataStoreName);
        if (dataStore is null)
        {
            return "Would need manual review. The source layer references a datastore that was not present in the filtered GeoServer discovery result.";
        }

        if (!IsPostGisDataStore(dataStore))
        {
            return "Would need manual review. Only PostGIS-backed GeoServer layers can be published directly to the Honua catalog by this apply slice.";
        }

        return TryResolveCatalogTarget(layer, dataStore, out _, out var targetError)
            ? "Would be created"
            : $"Would need manual review. {targetError}";
    }

    private static string JoinReasons(IEnumerable<string?> reasons, string? fallback)
    {
        var distinct = reasons
            .Where(static reason => !string.IsNullOrWhiteSpace(reason))
            .Select(static reason => reason!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return distinct.Length > 0
            ? string.Join(' ', distinct)
            : (fallback?.Trim() ?? string.Empty);
    }

    private static GeoServerImportResult CreateFailedApplyPlanResult(
        GeoServerServiceInfo serviceInfo,
        MigrationApplyPlanArtifact applyPlan,
        MigrationApplyExecutionArtifact applyExecution,
        GeoServerImportRequest request,
        TimeSpan duration,
        List<string> warnings,
        string failureMessage)
        => GeoServerImportResult.CreateFailure(
                request.GeoServerRestUrl,
                request.TargetHonuaUrl,
                failureMessage,
                duration)
            with
        {
            SourceGeoServerVersion = serviceInfo.Version,
            FailedResources = applyExecution.Summary.FailedStepCount,
            ResourcesPlanned = applyPlan.Summary.TotalStepCount,
            ResourcesApplied = applyExecution.Summary.AppliedStepCount,
            ResourcesAlreadyApplied = applyExecution.Summary.AlreadyAppliedStepCount,
            ResourcesManualReview = applyExecution.Summary.ManualReviewStepCount,
            ResourcesUnsupported = applyExecution.Summary.UnsupportedStepCount,
            Warnings = warnings,
            ApplyPlan = applyPlan,
            ApplyExecution = applyExecution
        };
}

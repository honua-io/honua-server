// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoServerImportService
{
    private async Task<MigrationApplyExecutionStepResult> ExecuteApplyStepAsync(
        MigrationApplyPlanStep step,
        ApplyStepScope scope,
        CancellationToken cancellationToken)
    {
        if (step.Disposition == "unsupported")
        {
            return CreateExecutionStepResult(
                step,
                "unsupported",
                "The source item is unsupported by the reviewed GeoServer migration plan.");
        }

        if (step.Disposition == "manual-review")
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                DescribeHeldStep(step, scope));
        }

        // Slice 1: persist layer-group catalog entries as Honua services. Data-copy,
        // style migration, and per-layer membership for layer groups are deferred to
        // follow-on slices and recorded as manual-review evidence by the manifest.
        if (string.Equals(step.Kind, "layer-group", StringComparison.Ordinal))
        {
            // Defensive scoping: reject layer-group catalog writes whose
            // owning workspace is not part of the operator's requested scope.
            if (scope.LayerGroupsById.TryGetValue(step.SourceId, out var scopeGroup) &&
                !IsWorkspaceInScope(scope.FilteredResources, scopeGroup.WorkspaceName))
            {
                // IsWorkspaceInScope returns true (short-circuiting this branch) whenever
                // WorkspaceName is null/whitespace, so reaching here guarantees it is set.
                var rejectedWorkspaceName = scopeGroup.WorkspaceName!;
                Log.WorkspaceWriteRejected(_logger, "layer-group", rejectedWorkspaceName);
                return CreateExecutionStepResult(
                    step,
                    "manual-review",
                    $"Catalog write for layer-group '{step.SourceId}' rejected: source workspace '{rejectedWorkspaceName}' is outside the requested workspace scope (issue #1098).");
            }

            return await ApplyLayerGroupCatalogStepAsync(
                    new LayerGroupCatalogStepContext
                    {
                        Step = step,
                        LayerGroupsById = scope.LayerGroupsById,
                        Layers = scope.FilteredResources.Layers,
                        Request = scope.Request,
                        CollidingServiceNames = scope.CollidingServiceNames
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (!string.Equals(step.Kind, "layer", StringComparison.Ordinal))
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "This apply slice only publishes PostGIS-backed GeoServer feature layers; other item kinds are retained as review records.");
        }

        if (!scope.LayersById.TryGetValue(step.SourceId, out var layer))
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "The source layer was not present in the filtered GeoServer discovery result.");
        }

        // Defensive scoping: reject layer catalog writes whose owning
        // workspace is not part of the operator's requested scope.
        if (!IsWorkspaceInScope(scope.FilteredResources, layer.WorkspaceName))
        {
            // IsWorkspaceInScope returns true (short-circuiting this branch) whenever
            // WorkspaceName is null/whitespace, so reaching here guarantees it is set.
            var rejectedWorkspaceName = layer.WorkspaceName!;
            Log.WorkspaceWriteRejected(_logger, "layer", rejectedWorkspaceName);
            return CreateExecutionStepResult(
                step,
                "manual-review",
                $"Catalog write for layer '{step.SourceId}' rejected: source workspace '{rejectedWorkspaceName}' is outside the requested workspace scope (issue #1098).");
        }

        if (string.IsNullOrWhiteSpace(layer.DataStoreName))
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "The source layer is not backed by a GeoServer feature datastore; raster and virtual layers are not applied by this slice.");
        }

        var dataStore = ResolveDataStore(scope.DataStoresByKey, layer.WorkspaceName, layer.DataStoreName);
        if (dataStore is null)
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "The source layer references a datastore that was not present in the filtered GeoServer discovery result.");
        }

        if (!IsPostGisDataStore(dataStore))
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "Only PostGIS-backed GeoServer layers can be published directly to the Honua catalog by this apply slice.");
        }

        if (_layerPublishingService == null)
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "The target catalog publishing service is unavailable, so the layer remains a replayable apply-plan step.");
        }

        if (!TryResolveCatalogTarget(layer, dataStore, out var target, out var targetError))
        {
            return CreateExecutionStepResult(step, "manual-review", targetError);
        }

        // Slice 2: when applyMode + catalog writer are configured, try to
        // copy feature data from the source PostGIS table into the Honua catalog
        // database before publishing. The copy is idempotent (skip when the
        // target table already exists with rows). On SourceMissing we fall
        // through to the original publish path which preserves slice-1 behavior.
        var publishSchema = target.Schema;
        var publishTable = target.Table;
        MigrationFeatureCopyRequest? copyRequest = null;
        MigrationFeatureCopyOutcome? copyOutcome = null;
        if (scope.Request.ApplyMode && _catalogWriter != null)
        {
            var copyTargetTable = BuildFeatureCopyTargetTable(target, step.SourceId);
            copyRequest = new MigrationFeatureCopyRequest
            {
                SourceSchema = target.Schema,
                SourceTable = target.Table,
                TargetSchema = FeatureCopySchema,
                TargetTable = copyTargetTable
            };
            try
            {
                copyOutcome = await _catalogWriter.CopyFeatureDataAsync(
                        _connectionProvider.GetConnectionString(),
                        copyRequest,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (copyOutcome.Status == MigrationFeatureCopyStatus.TargetHoldsOtherData)
                {
                    return CreateExecutionStepResult(
                        step,
                        "manual-review",
                        $"Target table honua_data.{copyTargetTable} already holds data that was not copied from this layer's source table, so it was neither reused nor overwritten.");
                }

                if (copyOutcome.Status == MigrationFeatureCopyStatus.Copied ||
                    copyOutcome.Status == MigrationFeatureCopyStatus.AlreadyApplied)
                {
                    publishSchema = FeatureCopySchema;
                    publishTable = copyTargetTable;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.ApplyStepFailed(_logger, "feature-copy", step.SourceId, ex);
                return CreateExecutionStepResult(
                    step,
                    "failed",
                    $"Feature data copy for layer '{step.SourceId}' failed unexpectedly and requires operator review.");
            }
        }

        var publishRequest = BuildLayerPublishRequest(
            new LayerPublishBuildContext
            {
                Step = step,
                Layer = layer,
                Schema = publishSchema,
                Table = publishTable,
                SecurityRules = scope.FilteredResources.SecurityRules,
                Request = scope.Request
            });

        var rowsNote = DescribeRows(copyOutcome, target, publishTable);
        var freshCopyRequest = copyOutcome?.Status == MigrationFeatureCopyStatus.Copied ? copyRequest : null;
        try
        {
            var publishedLayer = await _layerPublishingService.PublishLayerAsync(
                    _connectionProvider.GetConnectionString(),
                    publishRequest,
                    cancellationToken)
                .ConfigureAwait(false);

            return CreateExecutionStepResult(
                step,
                "applied",
                $"Published catalog layer {publishedLayer.StorageLayerId} from target table {publishSchema}.{publishTable}. {rowsNote}",
                publishedLayer.StorageLayerId);
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.Conflict)
        {
            if (ex.LayerId is null)
            {
                await DiscardFreshCopyIfNeededAsync(step, freshCopyRequest, cancellationToken).ConfigureAwait(false);
            }

            return await HandleLayerPublishingConflictAsync(
                    new LayerPublishConflict
                    {
                        Step = step,
                        PublishRequest = publishRequest,
                        RowsNote = rowsNote,
                        ExistingLayerId = ex.LayerId,
                        IsSourceTable = string.Equals(publishTable, target.Table, StringComparison.Ordinal),
                        PublishedLayerIdsBySourceId = scope.PublishedLayerIdsBySourceId
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.NotFound)
        {
            Log.ApplyStepFailed(_logger, $"layer-publish:{ex.ErrorKind}", step.SourceId, ex);
            await DiscardFreshCopyIfNeededAsync(step, freshCopyRequest, cancellationToken).ConfigureAwait(false);
            return CreateUnpublishedLayerResult(step, DescribeMissingResource($"{publishSchema}.{publishTable}", copyOutcome));
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.Validation)
        {
            await DiscardFreshCopyIfNeededAsync(step, freshCopyRequest, cancellationToken).ConfigureAwait(false);
            return CreateUnpublishedLayerResult(step, DescribeRefusedTable($"{publishSchema}.{publishTable}", copyOutcome, ex.Message));
        }
        catch (LayerPublishingException ex)
        {
            Log.ApplyStepFailed(_logger, $"layer-publish:{ex.ErrorKind}", step.SourceId, ex);
            await DiscardFreshCopyIfNeededAsync(step, freshCopyRequest, cancellationToken).ConfigureAwait(false);
            return CreateExecutionStepResult(
                step,
                "failed",
                "The catalog apply step failed in the target catalog publisher and requires operator review.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ApplyStepFailed(_logger, "layer-publish", step.SourceId, ex);
            await DiscardFreshCopyIfNeededAsync(step, freshCopyRequest, cancellationToken).ConfigureAwait(false);
            return CreateExecutionStepResult(
                step,
                "failed",
                "The catalog apply step failed unexpectedly and requires operator review.");
        }
    }

    private async Task DiscardFreshCopyIfNeededAsync(
        MigrationApplyPlanStep step,
        MigrationFeatureCopyRequest? freshCopyRequest,
        CancellationToken cancellationToken)
    {
        if (freshCopyRequest is not null)
        {
            await DiscardUnpublishedCopyAsync(step, freshCopyRequest, cancellationToken).ConfigureAwait(false);
        }
    }
}

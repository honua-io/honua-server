// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.Metadata;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoservicesLayerPublicationService
{
    private readonly ILayerPublishingService? _layerPublishingService;
    private readonly IGeoServicesStyleConverter? _styleConverter;
    private readonly ILayerStyleCatalog? _styleCatalog;
    private readonly ILayerReconciliationService? _reconciliationService;
    private readonly IMetadataV2GraphWriteBaseReader? _metadataWriteBaseReader;
    private readonly IEditedLayerCacheInvalidator? _cacheInvalidator;
    private readonly ILogger<GeoservicesLayerPublicationService> _logger;

    public GeoservicesLayerPublicationService(
        ILogger<GeoservicesLayerPublicationService> logger,
        ILayerPublishingService? layerPublishingService = null,
        IGeoServicesStyleConverter? styleConverter = null,
        ILayerStyleCatalog? styleCatalog = null,
        ILayerReconciliationService? reconciliationService = null,
        IMetadataV2GraphStore? metadataGraphStore = null,
        IEditedLayerCacheInvalidator? cacheInvalidator = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _layerPublishingService = layerPublishingService;
        _styleConverter = styleConverter;
        _styleCatalog = styleCatalog;
        _reconciliationService = reconciliationService;
        _cacheInvalidator = cacheInvalidator;
        // The catalog-reconciliation read-back needs the genuinely-persisted current
        // graph (where AutoPublish materialized res-layer-{layerId}), never the V1-catalog compat
        // synthesis. The Postgres store implements this seam; a non-implementing test double leaves
        // the reader null and catalog reconciliation is skipped.
        _metadataWriteBaseReader = metadataGraphStore as IMetadataV2GraphWriteBaseReader;
    }

    public bool ReconciliationEnabled => _reconciliationService is not null;

    public async Task<PublishedLayerSummary?> TryPublishImportedLayerAsync(
        GeoservicesImportRequest request,
        string targetSchema,
        GeoservicesLayerInfo layerInfo,
        List<string> warnings,
        IProgress<GeoservicesImportProgress>? progress,
        string jobId,
        DateTimeOffset startedAt,
        int featuresProcessed,
        string connectionString,
        CancellationToken cancellationToken,
        bool supportsAttachments = false,
        bool replacingExistingTarget = false,
        IReadOnlyDictionary<long, long>? replacedSourceObjectIds = null,
        IImportedAttachmentStore? importedAttachmentStore = null)
    {
        if (_layerPublishingService == null)
        {
            warnings.Add("AutoPublish was requested, but no layer publishing service is registered for this server.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(request.ServiceName))
        {
            warnings.Add("AutoPublish was requested, but no target serviceName was supplied; the imported table was not published.");
            return null;
        }

        try
        {
            GeoservicesImportService.ReportProgress(
                progress,
                jobId,
                startedAt,
                GeoservicesImportStatus.Publishing,
                request,
                "Publishing imported layer",
                featuresProcessed,
                featuresProcessed,
                layerInfo.Name);

            var publishRequest = BuildPublishRequest(new(request, targetSchema, layerInfo) { SupportsAttachments = supportsAttachments });
            var published = await _layerPublishingService.PublishLayerAsync(
                    connectionString,
                    publishRequest,
                    cancellationToken)
                .ConfigureAwait(false);
            WarnWhenSourceLayerIdNotKept(layerInfo, published, warnings);

            await TryAttachLayerStyleAsync(
                    published,
                    layerInfo,
                    request,
                    warnings,
                    cancellationToken)
                .ConfigureAwait(false);
            await RemapReplacedAttachmentsAsync(
                    new ReplacedAttachmentRemapContext
                    {
                        Published = published,
                        Request = request,
                        ReplacingExistingTarget = replacingExistingTarget,
                        ReplacedSourceObjectIds = replacedSourceObjectIds,
                        ImportedAttachmentStore = importedAttachmentStore,
                        Warnings = warnings
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            return published;
        }
        catch (LayerPublishingException ex) when (
            replacingExistingTarget &&
            ex.ErrorKind == LayerPublishingErrorKind.Conflict &&
            ex.LayerId is not null)
        {
            var publishRequest = BuildPublishRequest(new(request, targetSchema, layerInfo) { SupportsAttachments = supportsAttachments });
            PublishedLayerSummary? rewritten = null;
            try
            {
                rewritten = await _layerPublishingService.RewritePublishedLayerFieldsAsync(
                        connectionString,
                        ex.LayerId.Value,
                        publishRequest,
                        cancellationToken)
                    .ConfigureAwait(false);
                warnings.AddRange(rewritten?.Warnings ?? []);
            }
            catch (Exception rewriteException) when (rewriteException is not OperationCanceledException)
            {
                Log.PublishedFieldRewriteFailed(_logger, ex.LayerId.Value, request.TableName, rewriteException);
                warnings.Add(PublicationFailureReason(request, rewriteException,
                    "Published field metadata could not be rewritten for the replaced table."));
                if (request.Target is not null) return null;
            }

            if (request.Target is not null && rewritten is not null &&
                !string.Equals(rewritten.ServiceName, request.Target.ServiceName, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("The existing publication does not match the planned import service.");
                return null;
            }

            try
            {
                // Replacing a table does not create a new publication. Reuse the existing layer and
                // rebuild its canonical feature snapshot so tile reads observe the committed table.
                // Field metadata is rewritten first: the snapshot only projects columns already
                // recorded on the layer. Returning the summary also lets attachment copy and
                // reconciliation continue.
                await RefreshReplacedTableAsync(new(connectionString, targetSchema, request.TableName), cancellationToken)
                    .ConfigureAwait(false);

                var existingLayer = rewritten;
                if (existingLayer is null)
                {
                    var existingLayers = await _layerPublishingService.ListPublishedLayersAsync(
                            connectionString,
                            request.ServiceName,
                            cancellationToken)
                        .ConfigureAwait(false);
                    existingLayer = existingLayers.FirstOrDefault(layer => layer.StorageLayerId == ex.LayerId.Value);
                }

                if (existingLayer is not null)
                {
                    await TryAttachLayerStyleAsync(
                            existingLayer,
                            layerInfo,
                            request,
                            warnings,
                            cancellationToken)
                        .ConfigureAwait(false);
                    await RemapReplacedAttachmentsAsync(
                            new ReplacedAttachmentRemapContext
                            {
                                Published = existingLayer,
                                Request = request,
                                ReplacingExistingTarget = replacingExistingTarget,
                                ReplacedSourceObjectIds = replacedSourceObjectIds,
                                ImportedAttachmentStore = importedAttachmentStore,
                                Warnings = warnings
                            },
                            cancellationToken)
                        .ConfigureAwait(false);
                    return existingLayer;
                }

                warnings.Add("The existing published layer was refreshed, but its catalog entry could not be resolved.");
                return null;
            }
            catch (Exception recoveryException) when (recoveryException is not OperationCanceledException)
            {
                Log.AutoPublishFailed(_logger, request.TableName, request.ServiceName!, recoveryException);
                warnings.Add(PublicationFailureReason(request, recoveryException,
                    "AutoPublish was requested, but publishing did not complete."));
                return null;
            }
        }
        catch (LayerPublishingException ex)
        {
            warnings.Add(PublicationFailureReason(request, ex, "AutoPublish was requested, but publishing did not complete."));
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.AutoPublishFailed(_logger, request.TableName, request.ServiceName!, ex);
            warnings.Add("AutoPublish was requested, but publishing did not complete.");
            return null;
        }
    }

    private static LayerPublishRequest BuildPublishRequest(IntendedLayer layer)
    {
        var (request, _, layerInfo) = layer;
        var columnMap = GeoservicesImportColumns.Map(layerInfo);
        return new()
        {
            Schema = layer.Schema,
            Table = request.TableName,
            LayerName = string.IsNullOrWhiteSpace(layerInfo.Name) ? request.TableName : layerInfo.Name,
            Description = layerInfo.Description,
            GeometryColumn = string.IsNullOrEmpty(layerInfo.GeometryType) ? null : "geom",
            GeometryType = string.IsNullOrWhiteSpace(layerInfo.GeometryType)
                ? null
                : GeoservicesImportService.MapEsriGeometryType(
                    layerInfo.GeometryType,
                    hasZ: false,
                    hasM: false),
            HasZ = layerInfo.HasZ,
            HasM = layerInfo.HasM,
            Srid = GeoservicesImportService.ResolveTargetSrid(request.TargetSrid, layerInfo),
            PrimaryKey = FieldNames.ObjectId,
            GlobalIdField = GeoservicesImportColumns.ResolveGlobalIdField(layerInfo) is { } globalId ? columnMap.MapReference(globalId.Name) : null,
            EditorTracking = GeoservicesImportColumns.ResolveEditorTracking(layerInfo, columnMap).Tracking,
            SupportsAttachments = layer.SupportsAttachments,
            Fields = [],
            ServiceName = request.ServiceName,
            PreferredServiceLayerIndex = layerInfo.Id >= 0 ? layerInfo.Id : null,
            PublicName = request.Target?.PublicName,
            FolderId = request.Target is { } target ? new(target.FolderId) : default,
            Namespace = request.Target?.Namespace,
            ImportTarget = request.Target,
            Enabled = true,
            FieldDomains = GeoservicesImportColumns.BuildFieldDomainMap(layerInfo),
            // Physical column names, including reserved-name disambiguation, so publish
            // matches the introspected table.
            Subtypes = GeoservicesImportColumns.RemapSubtypes(layerInfo.Subtypes, columnMap),
            AttributeRules = GeoservicesImportColumns.RemapAttributeRules(layerInfo.AttributeRules, columnMap)
        };
    }

    internal sealed record ReplacedTable(string ConnectionString, string Schema, string Table)
    {
        public IReadOnlyList<int> LayerIds { get; init; } = [];

        public string? ImportSource { get; init; }

        public IReadOnlyDictionary<long, long>? ReplacedSourceObjectIds { get; init; }

        public IImportedAttachmentStore? ImportedAttachmentStore { get; init; }

        public List<string>? Warnings { get; init; }
    }

    // Every Layer whose rows were committed is purged, including those committed before a later Layer failed.
    private async Task RefreshReplacedTableAsync(ReplacedTable replaced, CancellationToken cancellationToken)
    {
        IReadOnlyList<MaterializedFeatureRefreshResult> refreshed;
        try
        {
            refreshed = await _layerPublishingService!.RefreshMaterializedFeaturesForSourceTableAsync(
                    replaced.ConnectionString, replaced.Schema, replaced.Table, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SnapshotRefreshIncompleteException partial)
        {
            await ImportedSnapshotRefresher.InvalidateRefreshedLayersAsync(_cacheInvalidator, partial.Committed, CancellationToken.None)
                .ConfigureAwait(false);
            partial.ThrowIfCanceled();
            throw;
        }

        await ImportedSnapshotRefresher.InvalidateRefreshedLayersAsync(_cacheInvalidator, refreshed, cancellationToken)
            .ConfigureAwait(false);
    }

    private readonly record struct AttachmentRemapContext(
        string ImportSource,
        IReadOnlyDictionary<long, long> SourceObjectIds,
        IImportedAttachmentStore Store)
    {
        public List<string>? Warnings { get; init; }
    }

    // The replaced rows are committed, so the links of every layer change, also when its refresh fails: a later
    // refresh of that layer does not change them.
    private async Task RemapReplacedTableAttachmentsAsync(ReplacedTable replaced, CancellationToken cancellationToken)
    {
        if (replaced.ImportedAttachmentStore is null
            || replaced.ReplacedSourceObjectIds is null
            || string.IsNullOrWhiteSpace(replaced.ImportSource))
        {
            return;
        }

        var context = new AttachmentRemapContext(
            replaced.ImportSource,
            replaced.ReplacedSourceObjectIds,
            replaced.ImportedAttachmentStore)
        {
            Warnings = replaced.Warnings
        };
        foreach (var layerId in replaced.LayerIds)
        {
            await RemapReplacedLayerAttachmentsAsync(layerId, context, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static string PublicationFailureReason(GeoservicesImportRequest request, Exception exception, string fallback)
        => request.Target is not null && exception is LayerPublishingException
        {
            ErrorKind: LayerPublishingErrorKind.Conflict or LayerPublishingErrorKind.Validation or LayerPublishingErrorKind.NotFound
        } ? exception.Message : fallback;

    private sealed class ReplacedAttachmentRemapContext
    {
        public required PublishedLayerSummary Published { get; init; }
        public required GeoservicesImportRequest Request { get; init; }
        public required bool ReplacingExistingTarget { get; init; }
        public required IReadOnlyDictionary<long, long>? ReplacedSourceObjectIds { get; init; }
        public required IImportedAttachmentStore? ImportedAttachmentStore { get; init; }
        public required List<string> Warnings { get; init; }
    }

    private async Task RemapReplacedAttachmentsAsync(
        ReplacedAttachmentRemapContext context,
        CancellationToken cancellationToken)
    {
        if (!context.ReplacingExistingTarget
            || context.ImportedAttachmentStore is null
            || context.ReplacedSourceObjectIds is null)
        {
            return;
        }

        await RemapReplacedLayerAttachmentsAsync(
            context.Published.StorageLayerId,
            new AttachmentRemapContext(
                ComputeAttachmentImportSource(context.Request),
                context.ReplacedSourceObjectIds,
                context.ImportedAttachmentStore)
            {
                Warnings = context.Warnings
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RemapReplacedLayerAttachmentsAsync(
        int storageLayerId,
        AttachmentRemapContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var remap = new ImportedAttachmentRemap(storageLayerId, context.ImportSource, context.SourceObjectIds);
            await context.Store.RemapImportedAttachmentsAsync(remap, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.AttachmentObjectIdRemapFailed(_logger, storageLayerId, exception);
            context.Warnings?.Add($"Existing attachments of layer {storageLayerId} could not be remapped onto the replaced object ids.");
        }
    }

    internal static string ComputeAttachmentImportSource(GeoservicesImportRequest request)
    {
        var serviceUri = new UriBuilder(request.ServiceUrl)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;
        return Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{serviceUri.GetLeftPart(UriPartial.Path).TrimEnd('/')}:{request.LayerId}")));
    }

    private async Task TryAttachLayerStyleAsync(
        PublishedLayerSummary published,
        GeoservicesLayerInfo layerInfo,
        GeoservicesImportRequest request,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (_styleConverter == null || _styleCatalog == null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(layerInfo.DrawingInfoJson))
        {
            return;
        }

        JsonElement drawingInfoElement;
        try
        {
            using var drawingInfoDocument = JsonDocument.Parse(layerInfo.DrawingInfoJson);
            drawingInfoElement = drawingInfoDocument.RootElement.Clone();
        }
        catch (JsonException)
        {
            warnings.Add(
                "Source service returned a malformed 'drawingInfo' payload; the published layer was left unstyled.");
            return;
        }

        try
        {
            var geometryType = MapEsriGeometryTypeToMetadataV2(layerInfo.GeometryType);
            var conversion = _styleConverter.Convert(
                drawingInfoElement,
                published.StorageLayerId,
                published.LayerName,
                geometryType);

            await _styleCatalog
                .SetStyleAsync(
                    published.StorageLayerId,
                    conversion.MapLibreStyleJson,
                    layerInfo.DrawingInfoJson!,
                    revisedBy: GeoservicesStyleRevisedBy,
                    changeSummary: $"Style attached during Geoservices auto-publish from {request.ServiceUrl}",
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (var unsupported in conversion.Unsupported)
            {
                Log.AutoPublishStyleUnsupportedSymbolizer(
                    _logger,
                    published.StorageLayerId,
                    unsupported.Code,
                    unsupported.SymbolizerType);
                warnings.Add(BuildUnsupportedSymbolizerWarning(unsupported));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.AutoPublishStyleAttachFailed(_logger, published.StorageLayerId, ex);
            warnings.Add(
                "AutoPublish succeeded, but attaching the converted MapLibre style to the published layer failed; drawingInfo was not persisted.");
        }
    }

    private const string GeoservicesStyleRevisedBy = "geoservices-import";

    private static string BuildUnsupportedSymbolizerWarning(UnsupportedSymbolizerInfo unsupported)
    {
        if (string.IsNullOrWhiteSpace(unsupported.SymbolizerType))
        {
            return $"Imported renderer carried unsupported input ({unsupported.Code}): {unsupported.Guidance}";
        }

        return $"Imported renderer carried unsupported input ({unsupported.Code}, '{unsupported.SymbolizerType}'): {unsupported.Guidance}";
    }

    private static MetadataV2GeometryType MapEsriGeometryTypeToMetadataV2(string? esriGeometryType)
    {
        if (string.IsNullOrWhiteSpace(esriGeometryType))
        {
            return MetadataV2GeometryType.None;
        }

        return esriGeometryType.Trim().ToUpperInvariant() switch
        {
            "ESRIGEOMETRYPOINT" => MetadataV2GeometryType.Point,
            "ESRIGEOMETRYMULTIPOINT" => MetadataV2GeometryType.MultiPoint,
            "ESRIGEOMETRYPOLYLINE" => MetadataV2GeometryType.MultiLineString,
            "ESRIGEOMETRYLINE" => MetadataV2GeometryType.LineString,
            "ESRIGEOMETRYPOLYGON" => MetadataV2GeometryType.MultiPolygon,
            "ESRIGEOMETRYENVELOPE" => MetadataV2GeometryType.Polygon,
            _ => MetadataV2GeometryType.None
        };
    }

    private static void WarnWhenSourceLayerIdNotKept(
        GeoservicesLayerInfo layerInfo, PublishedLayerSummary published, List<string> warnings)
    {
        if (layerInfo.Id >= 0 && published.ServiceLayerIndex is { } index && index != layerInfo.Id)
        {
            warnings.Add(
                $"Source layer {layerInfo.Id} was published as layer {index} because Service '{published.ServiceName}' already uses layer {layerInfo.Id}.");
        }
    }

    private static partial class Log
    {
        [LoggerMessage(7832, LogLevel.Warning, "Auto-publish failed for imported table {TableName} into service {ServiceName}")]
        public static partial void AutoPublishFailed(ILogger logger, string tableName, string serviceName, Exception exception);

        [LoggerMessage(7833, LogLevel.Warning,
            "Auto-publish style attach failed for layer {LayerId}; drawingInfo and MapLibre style were not persisted")]
        public static partial void AutoPublishStyleAttachFailed(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(7834, LogLevel.Information,
            "Geoservices auto-publish flagged unsupported style input {Code} ('{SymbolizerType}') on layer {LayerId}")]
        public static partial void AutoPublishStyleUnsupportedSymbolizer(
            ILogger logger,
            int layerId,
            string code,
            string symbolizerType);

        [LoggerMessage(7841, LogLevel.Warning,
            "Reconciliation gate could not run for table {TableName}; import completed without a reconciliation verdict")]
        public static partial void ReconciliationGateUnavailable(ILogger logger, string tableName, Exception exception);

        [LoggerMessage(7842, LogLevel.Warning,
            "Published field metadata for layer {LayerId} could not be rewritten after replacing table {TableName}")]
        public static partial void PublishedFieldRewriteFailed(ILogger logger, int layerId, string tableName, Exception exception);

        [LoggerMessage(7849, LogLevel.Warning,
            "Layers published from table {TableName} were not refreshed after its rows were replaced")]
        public static partial void LayersNotRefreshed(ILogger logger, string tableName, Exception exception);

        [LoggerMessage(7843, LogLevel.Warning,
            "Existing attachments for layer {LayerId} could not be remapped onto the replaced object ids")]
        public static partial void AttachmentObjectIdRemapFailed(ILogger logger, int layerId, Exception exception);
    }
}

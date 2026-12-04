// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.Protocols.GeoServices.Models;
using Honua.Protocols.GeoServices.VectorTileServer.Models;
using Honua.Protocols.GeoServices.VectorTileServer.Services;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private const string DefaultMapServerCapabilities = "Map,Query,Data,Extract";

    internal const int CachedMapSpatialReferenceId = 3857;

    internal sealed record MapServerMetadataLayerDescriptor(
        int PublicLayerId,
        int StorageLayerId,
        string Name,
        MetadataV2Layer Publication,
        MetadataV2Object Resource);

    private static async Task<IResult> HandleGetServiceMetadata(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        if (!TryValidateMetadataFormat(context.Request.Query, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, formatError ?? "Output format is not supported.");
        }

        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "metadata",
            HonuaTelemetry.Protocols.MapServer,
            "*");
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "get-service-metadata");
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var (selection, publicationSelectionError) = await ResolveMapServerPublicationSelectionAsync(
                context, serviceId, cancellationToken).ConfigureAwait(false);
            if (publicationSelectionError is not null)
            {
                return publicationSelectionError;
            }
            var (service, snapshot, publishedLayers) = selection!;
            var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();

            var (accessibleLayers, accessError) = await AccessPolicyHelpers.FilterAccessibleResourcesAsync(
                context,
                publishedLayers,
                static layer => layer.Resource,
                service,
                AuthorizationOperation.Metadata,
                cancellationToken).ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            var visibleLayers = await WithoutRefusedLayersAsync(context, accessibleLayers, cancellationToken).ConfigureAwait(false);
            var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value;
            var featureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Honua.Server.MapServerEndpoints");
            // A layer's time extent over a hidden or masked field is left out of the service extent.
            var timeInfos = await RequestFanOut.SelectAsync(visibleLayers, async (layer, layerCancellation) =>
                GeoServicesWithheldFields.WithoutWithheldTimeFields(
                    await GeoServicesWithheldFields.HideMaskedFieldsAsync(context, layer.Resource, layerCancellation)
                        .ConfigureAwait(false),
                    await BuildTimeInfoSafeAsync(
                        layer.Resource,
                        layer.Publication,
                        snapshot,
                        featureReader,
                        logger,
                        layerCancellation).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
            var transformService = context.RequestServices.GetRequiredService<ICoordinateTransformService>();
            var serviceExtent = await ResolveCachedServiceExtentAsync(
                service,
                visibleLayers,
                transformService,
                cancellationToken).ConfigureAwait(false);
            var response = MapServiceToMapServerResponse(
                service with { Metadata = PublishedMetadataProjection.ForServiceResource(snapshot.Graph, service) },
                visibleLayers,
                serviceExtent,
                limitsOptions.Query.MaxRecordCount,
                limitsOptions.Tiles.MaxTileZoom,
                limitsOptions.Tiles.MaxTilesPerRequest,
                MergeServiceTimeInfo(timeInfos),
                await BuildSupportedFeatureExtensionsAsync(
                    context, resourceValidator, serviceId, service, snapshot, cancellationToken).ConfigureAwait(false));

            stopwatch.Stop();
            scope.SetSuccess(visibleLayers.Length);
            scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);

            return Results.Json(response, MapServerJsonContext.Default.MapServerResponse, contentType: "application/json");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            scope.RecordException(ex);
            throw;
        }
    }

    private static async Task<IResult> HandleGetLayerMetadata(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        if (!TryValidateMetadataFormat(context.Request.Query, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, formatError ?? "Output format is not supported.");
        }

        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var layerError = RouteValidationHelpers.ValidateLayerId(context, out var layerId);
        if (layerError is not null)
        {
            return layerError;
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "metadata",
            HonuaTelemetry.Protocols.MapServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "get-layer-metadata");
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
            var serviceLayerResult = await ServiceResourceValidationHelpers.ValidateServiceLayerV2Async(
                resourceValidator,
                serviceId,
                layerId,
                ServiceProtocols.MapServer,
                context,
                cancellationToken: cancellationToken);
            if (!serviceLayerResult.IsValid)
            {
                return serviceLayerResult.ErrorResult!;
            }

            var service = serviceLayerResult.Service!;
            var publication = serviceLayerResult.Publication!;
            var resource = serviceLayerResult.Resource!;

            var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, resource, AuthorizationOperation.Metadata, service, cancellationToken).ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value;

            var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var readableLayerIds = await ResolveReadableLayerIdsAsync(
                context, new(service, snapshot, ResolveMapServerMetadataLayers(snapshot, service, context)), cancellationToken).ConfigureAwait(false);
            var schemaResource = await ResolveCallerLayerSchemaAsync(
                context, new(resource, readableLayerIds), cancellationToken).ConfigureAwait(false);
            var drawingInfo = ResolveVisibleMapServerDrawingInfo(resource, schemaResource, snapshot);
            var featureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Honua.Server.MapServerEndpoints");
            var timeInfo = GeoServicesWithheldFields.WithoutWithheldTimeFields(schemaResource, await BuildTimeInfoSafeAsync(
                resource,
                publication,
                snapshot,
                featureReader,
                logger,
                cancellationToken).ConfigureAwait(false));

            var mapExtent = await ResolveCachedExtentAsync(
                service, [resource],
                context.RequestServices.GetRequiredService<ICoordinateTransformService>(),
                cancellationToken).ConfigureAwait(false);
            var response = MapLayerToMapServerLayerResponse(
                service,
                publication,
                schemaResource,
                snapshot,
                limitsOptions.Query.MaxRecordCount,
                mapExtent,
                drawingInfo,
                timeInfo: timeInfo);

            stopwatch.Stop();
            scope.SetSuccess(1);
            scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);

            return Results.Json(response, MapServerJsonContext.Default.MapServerLayerResponse, contentType: "application/json");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            scope.RecordException(ex);
            throw;
        }
    }

    private static bool TryValidateMetadataFormat(IQueryCollection query, out string? error)
        => TryValidateMetadataFormat(query.TryGetValue("f", out var formatValues) ? formatValues.ToString() : null, out error);

    private static bool TryValidateMetadataFormat(Dictionary<string, StringValues> values, out string? error)
        => TryValidateMetadataFormat(values.TryGetValue("f", out var formatValues) ? formatValues.ToString() : null, out error);

    private static bool TryValidateMetadataFormat(string? format, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(format))
        {
            return true;
        }

        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        error = $"Output format '{format}' is not supported.";
        return false;
    }

    internal static MapServerResponse MapServiceToMapServerResponse(
        MetadataV2Service service,
        IReadOnlyList<MapServerMetadataLayerDescriptor> layers,
        GeoServicesExtent serviceExtent,
        int maxRecordCount,
        int maxTileZoom,
        int maxExportTilesCount,
        FeatureServerTimeInfo? timeInfo,
        string supportedExtensions)
    {
        var visibleFeatureLayers = layers.Where(static layer => HasMapServerGeometry(layer.Resource)).ToArray();
        var visibleTables = layers.Where(static layer => !HasMapServerGeometry(layer.Resource)).ToArray();
        var cachedDrawing = MetadataV2MapServerDrawing.UsesCachedDrawing(service);

        return new MapServerResponse
        {
            ServiceDescription = service.Metadata.Description,
            MapName = service.EffectivePublicName,
            Description = service.Metadata.Description,
            SpatialReference = serviceExtent.SpatialReference,
            Layers = [.. visibleFeatureLayers.Select(layer => new MapServerLayerInfo
            {
                Id = layer.PublicLayerId,
                Name = layer.Name,
                DefaultVisibility = layer.Resource.Display?.DefaultVisibility ?? true,
                MinScale = layer.Resource.Display?.MinScale ?? 0,
                MaxScale = layer.Resource.Display?.MaxScale ?? 0
            })],
            Tables = [.. visibleTables.Select(layer => new MapServerTableInfo
            {
                Id = layer.PublicLayerId,
                Name = layer.Name
            })],
            CopyrightText = string.IsNullOrWhiteSpace(service.Metadata.Attribution)
                ? service.Metadata.License ?? string.Empty
                : service.Metadata.Attribution,
            License = service.Metadata.License,
            Publisher = service.Metadata.Publisher,
            Links = GeoServicesGovernanceProjection.ProjectLinks(service.Metadata),
            // GIF is intentionally omitted: the SkiaSharp-backed export renderer ships no
            // GIF encoder and the export handler rejects format=gif, so advertising it here
            // would let capabilities claim an output the service cannot produce.
            SupportedImageFormatTypes = "PNG,PNG8,PNG24,PNG32,JPG",
            // The current MapServer implementation only accepts a narrow dynamicLayers subset
            // for interoperability; do not advertise the full ArcGIS dynamic-layer contract.
            SupportsDynamicLayers = false,
            SingleFusedMapCache = cachedDrawing,
            ExportTilesAllowed = cachedDrawing,
            MaxExportTilesCount = cachedDrawing ? maxExportTilesCount : 0,
            Units = "esriMeters",
            Capabilities = BuildMapServerCapabilities(),
            SupportedExtensions = supportedExtensions,
            FullExtent = serviceExtent,
            InitialExtent = serviceExtent,
            MaxImageWidth = service.Settings?.MaxImageWidth ?? 4096,
            MaxImageHeight = service.Settings?.MaxImageHeight ?? 4096,
            MaxRecordCount = maxRecordCount,
            SupportedQueryFormats = string.Join(",", NormalizeSupportedQueryFormats(service.Settings?.SupportedFormats)),
            MinScale = ResolveServiceMinScale(layers) ?? 0,
            MaxScale = ResolveServiceMaxScale(layers) ?? 0,
            TimeInfo = timeInfo,
            DocumentInfo = new MapServerDocumentInfo
            {
                Title = service.Metadata.Title ?? service.EffectivePublicName,
                Author = service.Metadata.ContactPoint?.Name ?? "",
                Comments = service.Metadata.Description ?? "",
                Subject = service.Metadata.Publisher ?? "",
                Credits = service.Metadata.Attribution ?? ""
            },
            TileInfo = cachedDrawing ? BuildTileInfo(maxTileZoom) : null
        };
    }

    private static async Task<string> BuildSupportedFeatureExtensionsAsync(
        HttpContext context, IResourceValidator resourceValidator, string serviceId,
        MetadataV2Service service, MetadataV2GraphSnapshot snapshot, CancellationToken cancellationToken)
    {
        // GeoServices clients treat {name}/FeatureServer and {name}/VersionManagementServer as
        // extensions of the {name}/MapServer service and read this list to decide whether the
        // feature service is a versioned workspace. When the MapServer route resolves a map-only
        // service that shares its name with the feature service, describe the extensions of the
        // service the sibling FeatureServer route actually serves.
        if (!service.Protocols.Contains(ServiceProtocols.FeatureServer, StringComparer.OrdinalIgnoreCase))
        {
            var featureService = await resourceValidator
                .ValidateServiceV2Async(serviceId, ServiceProtocols.FeatureServer, cancellationToken)
                .ConfigureAwait(false);
            if (!featureService.IsValid)
            {
                return string.Empty;
            }

            service = featureService.Resource!;
        }

        // FeatureServer itself remains available for external/non-versioned readers. The
        // companion VMS requires the exact bound publication capability and its own gate.
        var (publications, error) = await AccessPolicyHelpers.FilterAccessibleResourcesAsync(
            context, FeatureServerEndpoints.GetRoutableFeaturePublicationsV2(service, snapshot, context),
            static pair => pair.Resource, service, AuthorizationOperation.Metadata, cancellationToken).ConfigureAwait(false);
        if (error != null || publications.Length == 0)
        {
            return string.Empty;
        }

        var branchVersioning = await FeatureServerEndpoints.HasAccessibleBranchVersionedPublicationsAsync(
            context, service, snapshot, cancellationToken).ConfigureAwait(false);
        return FeatureServerEndpoints.IsVersionManagementAvailable(context, branchVersioning)
            ? "FeatureServer,VersionManagementServer"
            : "FeatureServer";
    }

    private static TileInfo BuildTileInfo(int maxTileZoom)
    {
        const double webMercatorOrigin = SpatialConstants.WebMercatorExtent;
        const int tileSize = 256;
        const int dpi = 96;
        var effectiveMaxZoom = Math.Clamp(maxTileZoom, 0, TileMath.MaxSupportedZoomLevel);
        var lods = new LevelOfDetail[effectiveMaxZoom + 1];
        for (var z = 0; z <= effectiveMaxZoom; z++)
        {
            var resolution = CalculateTileResolution(z);

            // Esri tiling-scheme convention: scale derives from the declared dpi
            // (z0 = 591657527.591555 for WebMercator), not the OGC 0.28mm pixel
            // (which yields 559082264.03, ~5.5% off the scheme every Esri client
            // compares against, toggling minScale/maxScale visibility one LOD off).
            var scale = CalculateTileScale(z);
            lods[z] = new LevelOfDetail
            {
                Level = z,
                Resolution = resolution,
                Scale = scale
            };
        }

        return new TileInfo
        {
            Rows = tileSize,
            Cols = tileSize,
            Dpi = dpi,
            Format = "PNG",
            Origin = new TileOrigin
            {
                X = -webMercatorOrigin,
                Y = webMercatorOrigin
            },
            SpatialReference = new SpatialReferenceJson
            {
                Wkid = 3857,
                LatestWkid = 3857
            },
            Lods = lods
        };
    }

    // The layer as this caller may see it: masked fields hidden, relationships only to layers this service lists for the caller.
    private static async Task<MetadataV2Object> ResolveCallerLayerSchemaAsync(
        HttpContext context,
        CallerLayerScope layer,
        CancellationToken cancellationToken)
    {
        var masked = await GeoServicesWithheldFields.HideMaskedFieldsAsync(
            context, layer.Resource, cancellationToken).ConfigureAwait(false);
        return masked.Relationships.Count == 0
            ? masked
            : masked with { Relationships = [.. masked.Relationships.Where(relationship => layer.ReadableResourceIds.Contains(relationship.RelatedResourceId))] };
    }

    // A layer refused to the caller is left out of listings; requesting it directly still answers 403.
    private static async Task<MapServerMetadataLayerDescriptor[]> WithoutRefusedLayersAsync(
        HttpContext context,
        IEnumerable<MapServerMetadataLayerDescriptor> layers,
        CancellationToken cancellationToken)
    {
        var listed = new List<MapServerMetadataLayerDescriptor>();
        foreach (var layer in layers)
        {
            if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, layer.Resource, cancellationToken)
                    .ConfigureAwait(false) is not null)
            {
                listed.Add(layer);
            }
        }

        return [.. listed];
    }

    private static async Task<IReadOnlySet<string>> ResolveReadableLayerIdsAsync(
        HttpContext context,
        MapServerPublicationSelection selection,
        CancellationToken cancellationToken)
    {
        var (readable, _) = await AccessPolicyHelpers.FilterAccessibleResourcesAsync(
            context, selection.Layers, static layer => layer.Resource, selection.Service,
            AuthorizationOperation.Metadata, cancellationToken).ConfigureAwait(false);
        return ReadableResourceIds(readable);
    }

    private static HashSet<string> ReadableResourceIds(IEnumerable<MapServerMetadataLayerDescriptor> layers)
        => layers.Select(static layer => layer.Resource.Metadata.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private readonly record struct CallerLayerScope(MetadataV2Object Resource, IReadOnlySet<string> ReadableResourceIds);

    internal static MapServerLayerResponse MapLayerToMapServerLayerResponse(
        MetadataV2Service service,
        MetadataV2Layer publication,
        MetadataV2Object resource,
        MetadataV2GraphSnapshot snapshot,
        int maxRecordCount,
        GeoServicesExtent mapExtent,
        JsonElement? drawingInfo = null,
        int? publicLayerIdOverride = null,
        string? layerNameOverride = null,
        string? definitionExpression = null,
        IReadOnlyList<MapServerFieldInfo>? extraFields = null,
        FeatureServerTimeInfo? timeInfo = null)
    {
        var sourcePublicLayerId = publication.LayerIndex
            ?? snapshot.ResolveStorageLayerId(publication)
            ?? snapshot.ResolveStorageLayerId(resource)
            ?? -1;
        var publicLayerId = publicLayerIdOverride ?? sourcePublicLayerId;
        var sourceLayerName = string.IsNullOrWhiteSpace(resource.Metadata.Name)
            ? publication.Metadata.Name
            : resource.Metadata.Name;
        var layerName = string.IsNullOrWhiteSpace(layerNameOverride)
            ? sourceLayerName
            : layerNameOverride;
        var objectIdField = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var displayField = ResolveDisplayField(resource, objectIdField);
        var layerCapabilities = BuildMapServerLayerCapabilities(resource);
        var hasGeometry = HasMapServerGeometry(resource);
        var governance = DescriptiveMetadataResolver.GovernanceFor(snapshot.Graph, resource, service);
        var descriptive = DescriptiveMetadataResolver.ForDataset(snapshot.Graph, new(resource, service, publication));

        return new MapServerLayerResponse
        {
            Id = publicLayerId,
            Name = string.IsNullOrWhiteSpace(layerName)
                ? publicLayerId.ToString(CultureInfo.InvariantCulture)
                : layerName,
            Type = hasGeometry ? "Feature Layer" : "Table",
            Description = descriptive.Description,
            CopyrightText = string.IsNullOrWhiteSpace(governance.Attribution)
                ? governance.License
                : governance.Attribution,
            License = governance.License,
            Publisher = governance.Publisher,
            Links = GeoServicesGovernanceProjection.ProjectLinks(governance),
            GeometryType = hasGeometry ? MapGeometryTypeToEsri(resource.ReadGeometryType()) : null,
            SpatialReference = mapExtent.SpatialReference,
            SourceSpatialReference = ToEsriSpatialReference(ResolveLayerSpatialReference(resource)),
            Extent = mapExtent,
            DisplayField = displayField,
            ObjectIdField = objectIdField,
            Fields =
            [
                .. resource.VisibleSchemaFields().Select(field => MapFieldInfoV2(field, objectIdField)),
                .. extraFields ?? [],
            ],
            Capabilities = layerCapabilities,
            SupportsAdvancedQueries = true,
            // Mirror hasAttachments + relationships from the same source the FeatureServer
            // layer metadata uses (canonical attachment capability + the canonical resource
            // relationships) so a MapServer sublayer advertises the related records and
            // attachments the equivalent FeatureServer layer does.
            HasAttachments = FeatureServerEndpoints.ResourceSupportsAttachmentsV2(resource),
            Relationships = FeatureServerEndpoints.BuildRelationshipResponseV2(resource, snapshot, service),
            MinScale = resource.Display?.MinScale ?? 0,
            MaxScale = resource.Display?.MaxScale ?? 0,
            DefaultVisibility = resource.Display?.DefaultVisibility ?? true,
            MaxRecordCount = maxRecordCount,
            DrawingInfo = drawingInfo.HasValue ? (object)drawingInfo.Value : null,
            DefinitionExpression = string.IsNullOrWhiteSpace(definitionExpression) ? null : definitionExpression,
            SupportedQueryFormats = string.Join(",", NormalizeSupportedQueryFormats(service.Settings?.SupportedFormats)),
            SupportsOrderBy = true,
            SupportsDistinct = true,
            SupportsPagination = true,
            // The FeatureServer-backed query path supports outStatistics on the same
            // layer, so advertise the capability here too — leaving this flag false
            // makes clients reading MapServer layer metadata incorrectly conclude
            // statistics are unavailable.
            SupportsStatistics = true,
            AdvancedQueryCapabilities = FeatureServerEndpoints.BuildAdvancedQueryCapabilities(
                supportsAdvancedQueries: true,
                supportsStatistics: true,
                supportsOrderBy: true,
                supportsDistinct: true,
                supportsPagination: true),
            TimeInfo = timeInfo
        };
    }

    private static FeatureServerTimeInfo? MergeServiceTimeInfo(
        IReadOnlyList<FeatureServerTimeInfo?> layerTimeInfos)
    {
        var timeInfos = layerTimeInfos.Where(static info => info?.TimeExtent is { Length: 2 }).ToArray();
        if (timeInfos.Length == 0)
        {
            return null;
        }

        var minimums = timeInfos
            .Select(static info => info!.TimeExtent![0])
            .Where(static value => value.HasValue)
            .Select(static value => value!.Value)
            .ToArray();
        var maximums = timeInfos
            .Select(static info => info!.TimeExtent![1])
            .Where(static value => value.HasValue)
            .Select(static value => value!.Value)
            .ToArray();
        long? min = minimums.Length > 0 ? minimums.Min() : null;
        long? max = maximums.Length > 0 ? maximums.Max() : null;
        var first = timeInfos[0]!;
        return new FeatureServerTimeInfo
        {
            StartTimeField = timeInfos.All(info => string.Equals(info!.StartTimeField, first.StartTimeField, StringComparison.OrdinalIgnoreCase))
                ? first.StartTimeField
                : null,
            EndTimeField = timeInfos.All(info => string.Equals(info!.EndTimeField, first.EndTimeField, StringComparison.OrdinalIgnoreCase))
                ? first.EndTimeField
                : null,
            TrackIdField = timeInfos.All(info => string.Equals(info!.TrackIdField, first.TrackIdField, StringComparison.OrdinalIgnoreCase))
                ? first.TrackIdField
                : null,
            TimeExtent = [min, max]
        };
    }

    private static async Task<FeatureServerTimeInfo?> BuildTimeInfoSafeAsync(
        MetadataV2Object resource,
        MetadataV2Layer publication,
        MetadataV2GraphSnapshot snapshot,
        IFeatureReader featureReader,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            return await FeatureServerEndpoints.BuildTimeInfoV2Async(
                resource,
                publication,
                snapshot,
                featureReader,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MapServerLog.TemporalExtentSkipped(
                logger,
                publication.LayerIndex ?? -1,
                resource.Metadata.Name ?? string.Empty,
                ex);
            return null;
        }
    }

    private static double CalculateTileResolution(int z)
    {
        const int tileSize = 256;
        var matrixSize = 1L << z;
        return 2.0 * SpatialConstants.WebMercatorExtent / (tileSize * (double)matrixSize);
    }

    private static double CalculateTileScale(int z)
    {
        const int dpi = 96;
        const double inchesPerMeter = 39.37;
        return CalculateTileResolution(z) * dpi * inchesPerMeter;
    }

    private static MapServerMetadataLayerDescriptor[] ResolveMapServerMetadataLayers(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        HttpContext context)
    {
        var descriptors = new List<MapServerMetadataLayerDescriptor>();
        foreach (var publication in MapServerPublicationResolver.ResolveLayerPublications(snapshot, service, TenantScopeHelpers.ResolveRequestTenantId(context)))
        {
            var publicLayerId = publication.LayerIndex!.Value;

            var resource = snapshot.ResolveResource(publication);
            if (resource is null)
            {
                continue;
            }

            var storageLayerId = snapshot.ResolveStorageLayerId(publication)
                ?? snapshot.ResolveStorageLayerId(resource)
                ?? publicLayerId;
            var layerName = string.IsNullOrWhiteSpace(resource.Metadata.Name)
                ? publication.Metadata.Name
                : resource.Metadata.Name;

            descriptors.Add(new MapServerMetadataLayerDescriptor(
                publicLayerId,
                storageLayerId,
                string.IsNullOrWhiteSpace(layerName)
                    ? publicLayerId.ToString(CultureInfo.InvariantCulture)
                    : layerName,
                publication,
                resource));
        }

        return [.. descriptors.OrderBy(static layer => layer.PublicLayerId)];
    }

    private static string[] NormalizeSupportedQueryFormats(IReadOnlyList<string>? formats)
    {
        if (formats == null || formats.Count == 0)
        {
            return ["JSON"];
        }

        return [.. formats.Select(static format => format.ToUpperInvariant()).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    // A bbox that cannot be projected into the tile CRS is left out, and when none remain the tile-scheme world is used so the extent matches tileInfo.
    private static async Task<GeoServicesExtent> ResolveCachedServiceExtentAsync(
        MetadataV2Service service,
        IReadOnlyList<MapServerMetadataLayerDescriptor> layers,
        ICoordinateTransformService transformService,
        CancellationToken cancellationToken)
        => await ResolveCachedExtentAsync(service, layers.Select(static layer => layer.Resource),
            transformService, cancellationToken).ConfigureAwait(false);

    internal static async Task<GeoServicesExtent> ResolveCachedExtentAsync(
        MetadataV2Service service,
        IEnumerable<MetadataV2Object> resources,
        ICoordinateTransformService transformService,
        CancellationToken cancellationToken)
    {
        var spatialReference = new SpatialReferenceJson
        {
            Wkid = CachedMapSpatialReferenceId,
            LatestWkid = CachedMapSpatialReferenceId
        };
        var projected = await VectorTileServerExtentResolver.ResolveAsync(
            resources,
            service.SpatialReference,
            new VectorTileSpatialReference
            {
                Wkid = CachedMapSpatialReferenceId,
                LatestWkid = CachedMapSpatialReferenceId
            },
            transformService,
            cancellationToken).ConfigureAwait(false);
        // WebMercatorMaxLatitude projects a few ulps past the closed 3857 square.
        // A cache client rejects that layer extent and does not open the sublayer
        // as a dataset.
        if (projected is { } extent
            && double.IsFinite(extent.Xmin)
            && double.IsFinite(extent.Ymin)
            && double.IsFinite(extent.Xmax)
            && double.IsFinite(extent.Ymax))
        {
            var limit = SpatialConstants.WebMercatorExtent;
            return new GeoServicesExtent
            {
                Xmin = Math.Clamp(extent.Xmin, -limit, limit),
                Ymin = Math.Clamp(extent.Ymin, -limit, limit),
                Xmax = Math.Clamp(extent.Xmax, -limit, limit),
                Ymax = Math.Clamp(extent.Ymax, -limit, limit),
                SpatialReference = spatialReference
            };
        }

        var world = SpatialConstants.WebMercatorExtent;
        return new GeoServicesExtent
        {
            Xmin = -world,
            Ymin = -world,
            Xmax = world,
            Ymax = world,
            SpatialReference = spatialReference
        };
    }

    private static double? ResolveServiceMinScale(IReadOnlyList<MapServerMetadataLayerDescriptor> layers)
    {
        var scales = layers
            .Select(static layer => layer.Resource.Display?.MinScale)
            .Where(static scale => scale is > 0)
            .Select(static scale => scale!.Value)
            .ToArray();
        return scales.Length > 0 ? scales.Max() : null;
    }

    private static double? ResolveServiceMaxScale(IReadOnlyList<MapServerMetadataLayerDescriptor> layers)
    {
        var scales = layers
            .Select(static layer => layer.Resource.Display?.MaxScale)
            .Where(static scale => scale is > 0)
            .Select(static scale => scale!.Value)
            .ToArray();
        return scales.Length > 0 ? scales.Min() : null;
    }

    private static MetadataV2SpatialReference ResolveLayerSpatialReference(MetadataV2Object resource)
        => resource.Spatial?.SpatialReference ?? MetadataV2SpatialReference.Wgs84;

    private static SpatialReferenceJson ToEsriSpatialReference(MetadataV2SpatialReference spatialReference)
        => new()
        {
            Wkid = spatialReference.ResolveSrid() ?? SpatialReference.WGS84.Wkid
        };

    private static bool HasMapServerGeometry(MetadataV2Object resource)
    {
        var geometryType = resource.ReadGeometryType();
        return geometryType != MetadataV2GeometryType.None ||
               resource.FindPrimaryGeometryField() is not null;
    }

    private static MapServerFieldInfo MapFieldInfoV2(MetadataV2Field field, string objectIdFieldName)
    {
        // The layer's object-id field must be typed esriFieldTypeOID regardless of its
        // SQL type so Esri clients can locate the OID field by type.
        var isObjectId = field.Name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase);
        return new()
        {
            Name = field.Name,
            Type = isObjectId ? "esriFieldTypeOID" : GeoServicesFieldConventions.MapFieldType(field.Type),
            Alias = field.Alias ?? field.Title ?? field.Name,
            // Esri clients require a positive length on string fields (a null length is
            // mapped to 0 and breaks inserts/updates). Fall back to the Esri-conventional
            // default when the column declares none.
            Length = !isObjectId && field.Type == MetadataV2FieldType.String
                ? GeoServicesFieldConventions.ResolveStringFieldLength(field.Length)
                : field.Length,
            Nullable = field.Nullable && !isObjectId,
            Editable = field.Editable && !isObjectId
                && field.Type is not MetadataV2FieldType.Geometry and not MetadataV2FieldType.Geography,
            DefaultValue = GeoServicesFieldConventions.NormalizeFieldDefault(field)
        };
    }

    private static string BuildMapServerCapabilities()
        => DefaultMapServerCapabilities;

    private static string BuildMapServerLayerCapabilities(MetadataV2Object resource)
    {
        var capabilities = new List<string>();
        if (HasMapServerGeometry(resource))
        {
            capabilities.Add("Map");
        }

        capabilities.Add("Query");
        capabilities.Add("Data");

        return string.Join(',', capabilities.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    // A saved renderer that names a hidden or masked field is not served, as the field is not listed.
    private static JsonElement? ResolveVisibleMapServerDrawingInfo(
        MetadataV2Object resource,
        MetadataV2Object schemaResource,
        MetadataV2GraphSnapshot snapshot)
        => GeoServicesWithheldFields.WithoutWithheldReferences(ResolveMapServerDrawingInfo(resource, snapshot), schemaResource);

    private static JsonElement? ResolveMapServerDrawingInfo(
        MetadataV2Object resource,
        MetadataV2GraphSnapshot snapshot)
    {
        if (TryResolveMapServerDrawingInfoExtension(resource, out var extensionDrawingInfo))
        {
            return extensionDrawingInfo;
        }

        foreach (var styleResourceId in resource.StyleResourceIds ?? Array.Empty<string>())
        {
            if (!snapshot.Index.ResourcesById.TryGetValue(styleResourceId, out var styleResource)
                || styleResource.Type != MetadataV2ObjectType.Style
                || styleResource.Style is null)
            {
                continue;
            }

            foreach (var encoding in styleResource.Style.Encodings ?? Array.Empty<MetadataV2StyleEncoding>())
            {
                if (!string.Equals(encoding.Encoding, "esri-drawing-info", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(encoding.Body))
                {
                    continue;
                }

                if (TryParseMapServerJsonElement(encoding.Body, out var drawingInfo))
                {
                    return drawingInfo;
                }
            }
        }

        return null;
    }

    private static bool TryResolveMapServerDrawingInfoExtension(
        MetadataV2Object resource,
        out JsonElement drawingInfo)
    {
        if (resource.Extensions is not null
            && (resource.Extensions.TryGetValue("geoservices:drawingInfo", out drawingInfo)
                || resource.Extensions.TryGetValue("drawingInfo", out drawingInfo))
            && drawingInfo.ValueKind != JsonValueKind.Null
            && drawingInfo.ValueKind != JsonValueKind.Undefined)
        {
            return true;
        }

        drawingInfo = default;
        return false;
    }

    private static bool TryParseMapServerJsonElement(string json, out JsonElement element)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            element = document.RootElement.Clone();
            return element.ValueKind != JsonValueKind.Null && element.ValueKind != JsonValueKind.Undefined;
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }
}

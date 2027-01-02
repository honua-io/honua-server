// Copyright (c) Honua. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    internal sealed record TileLayerDescriptor(
        int PublicLayerId,
        int StorageLayerId,
        MetadataV2Object Resource)
    {
        public MetadataV2ServiceLayerTriple? Source { get; init; }
    }

    private static async Task<IResult> HandleTile(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        if (!TryParseTileCoordinates(context, out var z, out var y, out var x))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid tile coordinates.");
        }

        var tileLimits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        if (z < tileLimits.MinTileZoom || z > tileLimits.MaxTileZoom)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Zoom level {z} is outside supported range ({tileLimits.MinTileZoom}-{tileLimits.MaxTileZoom}).");
        }

        if (!TileMath.ValidateTileCoordinates(x, y, z))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Tile coordinates are out of range.");
        }

        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Honua.Server.MapServerEndpoints");

        try
        {
            var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
            var serviceResult = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
                resourceValidator,
                serviceId,
                ServiceProtocols.MapServer,
                context,
                cancellationToken: cancellationToken);
            if (!serviceResult.IsValid)
            {
                return serviceResult.ErrorResult!;
            }

            var service = serviceResult.Service!;
            var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var publishedLayers = ResolveTileLayerDescriptors(snapshot, service, context);

            var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
                context,
                publishedLayers.Select(static layer => layer.Resource),
                service,
                AuthorizationOperation.Query,
                cancellationToken).ConfigureAwait(false);
            var accessError = access.RequireAny(publishedLayers.Select(static layer => layer.Resource));
            if (accessError != null)
            {
                return accessError;
            }

            MapServerLog.TileRequested(logger, serviceId, z, y, x);
            if (!MetadataV2MapServerDrawing.UsesCachedDrawing(service))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Dynamic MapServer drawing does not provide cached tiles.");
            }

            var stopwatch = Stopwatch.StartNew();
            using var activity = HonuaTelemetry.ActivitySource.StartActivity(
                HonuaTelemetry.Activities.MapServerExport, ActivityKind.Internal);
            activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.MapServer);
            activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
            activity?.SetTag(HonuaTelemetry.Tags.Operation, "tile");
            activity?.SetTag(HonuaTelemetry.Tags.TileZ, z);
            activity?.SetTag(HonuaTelemetry.Tags.TileY, y);
            activity?.SetTag(HonuaTelemetry.Tags.TileX, x);

            var renderResources = MapServerPaintOrder.BottomFirst(publishedLayers
                .Where(layer => IsTileLayerVisibleByDefault(layer.Resource))
                .Where(layer => IsTileLayerVisibleAtScale(layer.Resource, z))
                .Where(layer => access.IsAccessible(layer.Resource))
                .ToArray());
            var maxFeatures = service.Settings?.MaxFeaturesPerLayer ?? MaxFeaturesPerLayer;
            var serviceSrid = service.ResolveSrid(publishedLayers.Select(static layer => layer.Resource));
            var storage = CloudTileCache.CanStoreTilesOf(snapshot, renderResources.Select(static layer => layer.StorageLayerId))
                ? context.RequestServices.GetService<ICloudFileStorage>()
                : null;
            var storageOptions = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value;
            // The rendered PNG contains RLS-filtered feature geometry for the *current*
            // principal, so the cloud tile cache key MUST be partitioned by the effective
            // RLS predicate. Without it, principal A's tile would be served to principal B
            // for the same z/x/y, leaking rows RLS hides from B.
            var rlsFilterSource = context.RequestServices.GetService<IRowLevelSecurityFilterSource>();
            var rlsFingerprint = await BuildTileRlsFingerprintAsync(
                rlsFilterSource,
                renderResources,
                cancellationToken).ConfigureAwait(false);
            // Field masks can change style filters and symbol values just as RLS changes
            // rendered geometry. Partition cached PNGs by both effective policies.
            var fieldMaskSource = context.RequestServices.GetService<IFieldMaskSource>();
            var (fieldMaskFingerprint, renderLayers) = await ResolveTileFieldMaskSnapshotAsync(
                fieldMaskSource,
                renderResources,
                cancellationToken).ConfigureAwait(false);
            // A disabled cloud cache never reads the object, so it must not open the
            // feature database just to number a key. An enabled cache reuses a short-lived
            // observation: a hot hit does not wait on Postgres, and a database outage still
            // serves the last generation's tiles.
            var tileCacheKey = await TryBuildTileCacheKeyAsync(
                context,
                new MapServerTileCacheInput(snapshot, serviceId, service)
                {
                    RenderLayers = renderLayers,
                    ServiceSrid = serviceSrid,
                    MaxFeatures = maxFeatures,
                    RlsFingerprint = rlsFingerprint,
                    FieldMaskFingerprint = fieldMaskFingerprint,
                    Z = z,
                    Y = y,
                    X = x,
                    Storage = storage,
                    StorageOptions = storageOptions
                },
                cancellationToken).ConfigureAwait(false);
            if (tileCacheKey is null)
            {
                // Policy contains a parameter without an exact text form: draw fresh and never store.
                storage = null;
            }

            if (tileCacheKey is not null &&
                await GeoServicesCloudTileCache.TryReadAsync(storage, storageOptions, tileCacheKey, cancellationToken).ConfigureAwait(false) is { } cachedTile)
            {
                stopwatch.Stop();
                MapServerLog.TileCompleted(logger, serviceId, 0, stopwatch.Elapsed.TotalMilliseconds);
                HonuaTelemetry.SetSuccess(activity, 0);
                HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);
                return Results.Bytes(cachedTile.Data, cachedTile.ContentType);
            }

            var renderResult = await RenderRasterTileV2Async(
                context,
                serviceSrid,
                renderLayers,
                z,
                y,
                x,
                maxFeatures,
                cancellationToken).ConfigureAwait(false);
            if (!renderResult.IsSuccess)
            {
                return renderResult.Error!;
            }

            stopwatch.Stop();
            MapServerLog.TileCompleted(logger, serviceId, renderResult.FeatureCount, stopwatch.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(activity, renderResult.FeatureCount);
            HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);

            if (tileCacheKey is not null)
            {
                await GeoServicesCloudTileCache.TryWriteAsync(
                    storage,
                    storageOptions,
                    tileCacheKey,
                    renderResult.ImageBytes,
                    "image/png",
                    $"{z.ToString(CultureInfo.InvariantCulture)}-{x.ToString(CultureInfo.InvariantCulture)}-{y.ToString(CultureInfo.InvariantCulture)}.png",
                    ImmutableDictionary<string, string>.Empty
                        .Add("operation", "tile")
                        .Add("protocol", "MapServer")
                        .Add("serviceId", serviceId)
                        .Add("tileMatrixSetId", "WebMercatorQuad")
                        .Add("z", z.ToString(CultureInfo.InvariantCulture))
                        .Add("x", x.ToString(CultureInfo.InvariantCulture))
                        .Add("y", y.ToString(CultureInfo.InvariantCulture))
                        .Add("metadataEtag", snapshot.Etag),
                    cancellationToken).ConfigureAwait(false);
            }

            return Results.Bytes(renderResult.ImageBytes, "image/png");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MapServerLog.TileFailed(logger, serviceId, ex.Message, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "MapServer tile request failed.");
        }
    }

    private static bool TryParseTileCoordinates(HttpContext context, out int z, out int y, out int x)
    {
        z = 0;
        y = 0;
        x = 0;

        var zValue = context.GetRouteValue("z")?.ToString();
        var yValue = context.GetRouteValue("y")?.ToString();
        var xValue = context.GetRouteValue("x")?.ToString();

        return !string.IsNullOrWhiteSpace(zValue) &&
               int.TryParse(zValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out z) &&
               !string.IsNullOrWhiteSpace(yValue) &&
               int.TryParse(yValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out y) &&
               !string.IsNullOrWhiteSpace(xValue) &&
               int.TryParse(xValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out x);
    }

    internal static TileLayerDescriptor[] ResolveTileLayerDescriptors(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        HttpContext? context = null)
    {
        var descriptors = new List<TileLayerDescriptor>();
        foreach (var publication in MapServerPublicationResolver.ResolveLayerPublications(
                     snapshot, service, context is null ? null : TenantScopeHelpers.ResolveRequestTenantId(context)))
        {
            if (publication.LayerIndex is not int publicLayerId)
            {
                continue;
            }

            if (!snapshot.IsRoutable(publication))
            {
                continue;
            }

            var resource = snapshot.ResolveResource(publication)!;

            var storageLayerId = snapshot.ResolveStorageLayerId(publication)
                ?? snapshot.ResolveStorageLayerId(resource)
                ?? publicLayerId;
            descriptors.Add(new TileLayerDescriptor(publicLayerId, storageLayerId, resource)
            {
                Source = new MetadataV2ServiceLayerTriple(service, publication, resource)
                {
                    StorageLayerId = storageLayerId,
                    Snapshot = snapshot
                }
            });
        }

        return [.. descriptors.OrderBy(static layer => layer.PublicLayerId)];
    }

    private static RenderLayerDescriptor BuildTileRenderDescriptor(TileLayerDescriptor layer)
    {
        var geometryType = layer.Resource.ReadGeometryType();
        var primaryIdField = layer.Resource.FindPrimaryIdField();
        var hasGeometry = geometryType != MetadataV2GeometryType.None ||
                          layer.Resource.FindPrimaryGeometryField() is not null;
        return CreateRenderLayerDescriptorFromV2(
            layer.StorageLayerId,
            hasGeometry,
            geometryType,
            stableOrderField: primaryIdField?.Name ?? GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(layer.Resource),
            stableOrderFieldType: primaryIdField?.Type) with
        { Resource = layer.Resource, Source = layer.Source };
    }

    private static bool IsTileLayerVisibleByDefault(MetadataV2Object resource)
        => resource.Display?.DefaultVisibility ?? true;

    internal static bool IsTileLayerVisibleAtScale(MetadataV2Object resource, int z)
    {
        var scale = CalculateTileScale(z);
        var display = resource.Display;
        return (display?.MinScale is not > 0 || scale <= display.MinScale.Value) &&
               (display?.MaxScale is not > 0 || scale >= display.MaxScale.Value);
    }

    internal static RenderLayerDescriptor[] FilterRenderLayersForTileZoom(
        IReadOnlyList<RenderLayerDescriptor> renderLayers,
        int z)
        => renderLayers
            .Where(layer => layer.Resource is null || IsTileLayerVisibleAtScale(layer.Resource, z))
            .ToArray();

    private sealed record MapServerTileCacheInput(
        MetadataV2GraphSnapshot Snapshot,
        string ServiceId,
        MetadataV2Service Service)
    {
        public required RenderLayerDescriptor[] RenderLayers { get; init; }
        public required int ServiceSrid { get; init; }
        public required int MaxFeatures { get; init; }
        public required string? RlsFingerprint { get; init; }
        public required string FieldMaskFingerprint { get; init; }
        public required int Z { get; init; }
        public required int Y { get; init; }
        public required int X { get; init; }
        public required ICloudFileStorage? Storage { get; init; }
        public CloudStorageOptions? StorageOptions { get; init; }
    }

    private static async Task<string?> TryBuildTileCacheKeyAsync(
        HttpContext context,
        MapServerTileCacheInput input,
        CancellationToken cancellationToken)
    {
        if (input.RlsFingerprint is null)
        {
            return null;
        }

        var (tenantId, activeSchema) = ResolveTileScope(context);
        var tileScopeKey = FormatTileScopePartitionKey(tenantId, activeSchema);
        var generation = await ResolveTileCacheGenerationAsync(
            input.Storage,
            input.StorageOptions,
            context.RequestServices.GetService<IChangeTracker>(),
            TimeProvider.System,
            cancellationToken,
            tileScopeKey).ConfigureAwait(false);
        return BuildMapServerTileCacheKey(
            generation,
            input.StorageOptions,
            input.Snapshot,
            input.ServiceId,
            input.Service,
            input.RenderLayers,
            input.ServiceSrid,
            input.MaxFeatures,
            input.RlsFingerprint,
            input.FieldMaskFingerprint,
            input.Z,
            input.Y,
            input.X,
            tenantId,
            activeSchema);
    }

    // The tile-cache key includes the row-level-security predicate and its bound claim values, so one principal's tile is never served to a principal with different visibility.
    internal static Task<string?> BuildTileRlsFingerprintAsync(
        IRowLevelSecurityFilterSource? rlsFilterSource,
        TileLayerDescriptor[] renderResources,
        CancellationToken cancellationToken)
        => CloudTileCache.BuildRlsFingerprintAsync(
            rlsFilterSource,
            Array.ConvertAll(renderResources, static l => new TileCacheLayerPolicyTarget(l.StorageLayerId, l.Resource)),
            cancellationToken);

    internal static async Task<string> BuildTileFieldMaskFingerprintAsync(
        IFieldMaskSource? fieldMaskSource,
        TileLayerDescriptor[] renderResources,
        CancellationToken cancellationToken)
        => (await ResolveTileFieldMaskSnapshotAsync(fieldMaskSource, renderResources, cancellationToken)
            .ConfigureAwait(false)).Fingerprint;

    private static async Task<(string Fingerprint, RenderLayerDescriptor[] RenderLayers)> ResolveTileFieldMaskSnapshotAsync(
        IFieldMaskSource? fieldMaskSource,
        TileLayerDescriptor[] renderResources,
        CancellationToken cancellationToken)
    {
        var targets = Array.ConvertAll(renderResources, static l => new TileCacheLayerPolicyTarget(l.StorageLayerId, l.Resource));
        var snapshot = await CloudTileCache.ResolveFieldMaskSnapshotAsync(fieldMaskSource, targets, cancellationToken)
            .ConfigureAwait(false);
        var renderLayers = new RenderLayerDescriptor[renderResources.Length];
        for (var i = 0; i < renderResources.Length; i++)
        {
            // Pin even an empty set: the provider must not resolve a newer policy while
            // rendering or paging bytes that will be cached under this snapshot's key.
            renderLayers[i] = BuildTileRenderDescriptor(renderResources[i]) with
            {
                EnforcedMaskedFields = snapshot.MaskedFields[i]
            };
        }

        return (snapshot.Fingerprint, renderLayers);
    }

    internal static (string TenantId, string ActiveSchema) ResolveTileScope(HttpContext context)
        => CloudTileGenerationCache.ResolveScope(context);

    internal static string FormatTileScopePartitionKey(string? tenantId, string? activeSchema)
        => CloudTileCache.FormatScopeKey(tenantId, activeSchema);

    internal static void ResetTileGenerationCacheForTests()
        => CloudTileGenerationCache.ResetForTests();

    // A failed generation read keeps the last observation for that scope, or zero when this process has never seen one, and does not fail the tile request.
    internal static Task<long> ResolveTileCacheGenerationAsync(
        ICloudFileStorage? storage,
        CloudStorageOptions? storageOptions,
        IChangeTracker? changeTracker,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        string? scopeKey = null)
        => CloudTileGenerationCache.ResolveAsync(
            new TileGenerationRequest(storage, storageOptions, changeTracker)
            {
                TimeProvider = timeProvider,
                ScopeKey = scopeKey
            },
            cancellationToken);

    // Part of every cached tile key: raise it when the way a tile is drawn changes, so tiles drawn
    // the previous way are not served from the cache.
    private const int MapServerTileDrawingRevision = 2;

    internal static string BuildMapServerTileCacheKey(
        long generation,
        CloudStorageOptions? storageOptions,
        MetadataV2GraphSnapshot snapshot,
        string serviceId,
        MetadataV2Service service,
        IReadOnlyList<RenderLayerDescriptor> renderLayers,
        int serviceSrid,
        int maxFeatures,
        string rlsFingerprint,
        string fieldMaskFingerprint,
        int z,
        int y,
        int x,
        string? tenantId = null,
        string? activeSchema = null)
    {
        // Feature edits advance the change-log generation without changing the
        // metadata etag. Fold that generation into the key so a rendered tile is
        // not served after an edit. Generation 0 is the stable key when no tracker
        // observation is available.
        var renderLayerKey = string.Join(
            ',',
            renderLayers
                .Select(static layer => string.Join(
                    ':',
                    layer.LayerId.ToString(CultureInfo.InvariantCulture),
                    layer.HasGeometry ? "1" : "0",
                    layer.GeometryType.ToString())));
        var scopeKey = FormatTileScopePartitionKey(tenantId, activeSchema);
        var behaviorHash = GeoServicesCloudTileCache.Hash(string.Join(
            '|',
            snapshot.Etag,
            service.Metadata.Id,
            serviceSrid.ToString(CultureInfo.InvariantCulture),
            maxFeatures.ToString(CultureInfo.InvariantCulture),
            renderLayerKey,
            rlsFingerprint,
            fieldMaskFingerprint,
            generation.ToString(CultureInfo.InvariantCulture),
            MapServerTileDrawingRevision.ToString(CultureInfo.InvariantCulture),
            scopeKey));

        return GeoServicesCloudTileCache.BuildObjectKey(
            storageOptions,
            "mapserver",
            "tiles",
            serviceId,
            behaviorHash,
            "WebMercatorQuad",
            z.ToString(CultureInfo.InvariantCulture),
            x.ToString(CultureInfo.InvariantCulture),
            $"{y.ToString(CultureInfo.InvariantCulture)}.png");
    }

    internal sealed record MapServerTileCacheKeyRequest
    {
        public required long Generation { get; init; }
        public CloudStorageOptions? StorageOptions { get; init; }
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required string ServiceId { get; init; }
        public required MetadataV2Service Service { get; init; }
        public required IReadOnlyList<RenderLayerDescriptor> RenderLayers { get; init; }
        public required int ServiceSrid { get; init; }
        public required int MaxFeatures { get; init; }
        public required string RlsFingerprint { get; init; }
        public required string FieldMaskFingerprint { get; init; }
        public required int Z { get; init; }
        public required int Y { get; init; }
        public required int X { get; init; }
        public string? TenantId { get; init; }
        public string? ActiveSchema { get; init; }
        public string SqlQueryParamsFingerprint { get; init; } = string.Empty;
    }

    internal static string BuildMapServerTileCacheKey(MapServerTileCacheKeyRequest request)
    {
        var behaviorHash = GeoServicesCloudTileCache.Hash(BuildMapServerTileCacheIdentity(request));
        return GeoServicesCloudTileCache.BuildObjectKey(
            request.StorageOptions,
            "mapserver",
            "tiles",
            request.ServiceId,
            behaviorHash,
            "WebMercatorQuad",
            request.Z.ToString(CultureInfo.InvariantCulture),
            request.X.ToString(CultureInfo.InvariantCulture),
            $"{request.Y.ToString(CultureInfo.InvariantCulture)}.png");
    }

    private static string BuildMapServerTileCacheIdentity(MapServerTileCacheKeyRequest request)
    {
        var renderLayerKey = string.Join(
            ',',
            request.RenderLayers.Select(static layer => string.Join(
                ':',
                layer.LayerId.ToString(CultureInfo.InvariantCulture),
                layer.HasGeometry ? "1" : "0",
                layer.GeometryType.ToString())));
        var scopeKey = FormatTileScopePartitionKey(request.TenantId, request.ActiveSchema);
        var identity = string.Join(
            '|',
            request.Snapshot.Etag,
            request.Service.Metadata.Id,
            request.ServiceSrid.ToString(CultureInfo.InvariantCulture),
            request.MaxFeatures.ToString(CultureInfo.InvariantCulture),
            renderLayerKey,
            request.RlsFingerprint,
            request.FieldMaskFingerprint,
            request.Generation.ToString(CultureInfo.InvariantCulture),
            MapServerTileDrawingRevision.ToString(CultureInfo.InvariantCulture),
            scopeKey);
        return string.IsNullOrEmpty(request.SqlQueryParamsFingerprint)
            ? identity
            : $"{identity}|sqlparams:{request.SqlQueryParamsFingerprint.Length}:{request.SqlQueryParamsFingerprint}";
    }
}

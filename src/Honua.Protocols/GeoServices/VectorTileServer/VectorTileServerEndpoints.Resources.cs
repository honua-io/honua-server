// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// VectorTileServer resources surface for styles, sprites, and glyphs.
// The GeoServices REST default-style document (root.json) is composed from the
// canonical MapLibre style stored for each of the service's layers into a GL style v8 document
// whose vector source references this service's descriptor (url) and its
// tile/{z}/{y}/{x}.pbf route (tiles) (VectorTileStyleComposer). The composed style references sprite/glyphs (pointed at the
// scoped-minimal resources/sprites and resources/fonts routes below) ONLY when it has symbol
// layers; otherwise they stay omitted. style sub-resources other than root.json return 404.
//
// Sprites are scoped-minimal: resources/sprites/sprite[.json|.png|
// @2x.json|@2x.png] serve an empty sprite index / 1x1 transparent PNG. resources/fonts/
// {fontstack}/{range}.pbf serves the bundled face's glyphs for the requested fontstack and
// range, or not-found for an unserved fontstack or range (BundledGlyphs).

using System.Diagnostics;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.GeoServices.VectorTileServer.Services;
using Honua.ServiceDefaults;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.GeoServices.VectorTileServer;

internal static partial class VectorTileServerEndpoints
{
    // The single vector source id emitted in the composed style. GSR vector tile styles
    // conventionally use "esri"; clients bind layers to this source.
    private const string StyleSourceId = "esri";

    private static void MapResourcesEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/rest/services/{serviceId}/VectorTileServer/resources/styles",
                static (HttpContext context, CancellationToken cancellationToken) => HandleGetDefaultStyles(context))
            .WithDisplayName("Get Vector Tile Default Styles")
            .WithName("GetVectorTileDefaultStyles")
            .WithSummary("Get the default vector tile style document (root.json)")
            .WithDescription("Returns the GL style specification v8 JSON for the service, with the vector source referencing this service and its tile template.")
            .WithTags("VectorTileServer")
            .AllowAnonymous()
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces(200, contentType: JsonContentType)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}",
                static (HttpContext context, string resourcePath, CancellationToken cancellationToken)
                    => HandleGetStyleResource(context, resourcePath))
            .WithDisplayName("Get Vector Tile Style Resource")
            .WithName("GetVectorTileStyleResource")
            .WithSummary("Get a vector tile style sub-resource (root.json)")
            .WithDescription("Returns the root.json style document. Sprite and glyph sub-resources are served under resources/sprites and resources/fonts.")
            .WithTags("VectorTileServer")
            .AllowAnonymous()
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces(200, contentType: JsonContentType)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/VectorTileServer/resources/sprites/{spriteResource}",
                static (HttpContext context, string spriteResource, CancellationToken cancellationToken)
                    => HandleGetSpriteResource(context, spriteResource))
            .WithDisplayName("Get Vector Tile Sprite Resource")
            .WithName("GetVectorTileSpriteResource")
            .WithSummary("Get a vector tile sprite resource (sprite.json / sprite.png / @2x variants)")
            .WithDescription("Returns the scoped-minimal sprite index (empty JSON object) or sprite image (1x1 transparent PNG). Unknown sprite resources return 404.")
            .WithTags("VectorTileServer")
            .AllowAnonymous()
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces(200, contentType: VectorTileEmbeddedAssets.SpriteJsonContentType)
            .Produces(200, contentType: VectorTileEmbeddedAssets.SpritePngContentType)
            .Produces(404);

        endpoints.MapGet("/rest/services/{serviceId}/VectorTileServer/resources/fonts/{fontstack}/{range}.pbf",
                static (HttpContext context, string fontstack, string range, CancellationToken cancellationToken)
                    => HandleGetGlyphRange(context, fontstack, range))
            .WithDisplayName("Get Vector Tile Glyph Range")
            .WithName("GetVectorTileGlyphRange")
            .WithSummary("Get a vector tile glyph range PBF for a fontstack")
            .WithDescription("Returns the glyph PBF for the requested fontstack and range from the bundled sans-serif face. Unserved fontstacks and ranges return 404.")
            .WithTags("VectorTileServer")
            .AllowAnonymous()
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces(200, contentType: BundledGlyphs.PbfContentType)
            .Produces(404);
    }

    private static Task<IResult> HandleGetDefaultStyles(HttpContext context)
        => ComposeRootStyleAsync(context);

    private static Task<IResult> HandleGetStyleResource(HttpContext context, string resourcePath)
    {
        var normalized = (resourcePath ?? string.Empty).Trim('/');
        if (normalized.Length == 0
            || string.Equals(normalized, "root.json", StringComparison.OrdinalIgnoreCase))
        {
            return ComposeRootStyleAsync(context);
        }

        return Task.FromResult(StandardErrorHelpers.CreateNotFound(
            context,
            $"Style resource '{resourcePath}' is not available."));
    }

    private static async Task<IResult> ComposeRootStyleAsync(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);

        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "metadata",
            HonuaTelemetry.Protocols.VectorTileServer,
            "*");
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "get-default-styles");
        var stopwatch = Stopwatch.StartNew();

        try
        {
            // Same Query-operation selection as the tile route, so root.json styles the publication the
            // tiles render, even under per-layer operation grants.
            var resolved = await ResolveServicePrimaryAsync(context, serviceId, cancellationToken).ConfigureAwait(false);
            var service = resolved.Service!;
            if (resolved.Primary is not { } primary)
            {
                return resolved.Error ?? StandardErrorHelpers.CreateNotFound(
                    context,
                    "The VectorTileServer service has no accessible vector tile layer.");
            }

            var layers = resolved.Selection.Layers;
            var tileUrl = TileGeneration.Address(
                BuildTileTemplateUrl(context, service.Metadata.Name),
                await TileGeneration.AdvertiseAsync(context, GenerationTarget(resolved.Snapshot!, layers), cancellationToken).ConfigureAwait(false));
            var options = new VectorTileStyleOptions
            {
                StoredMapLibreJson = await ResolveVisibleStoredStyleAsync(context, primary.Resource, cancellationToken).ConfigureAwait(false),
                ServiceName = service.EffectivePublicName,
                SourceId = StyleSourceId,
                TileUrl = tileUrl,
                GeometryType = primary.Resource.ReadGeometryType(),
                SpriteUrl = BuildSpriteBaseUrl(context, service.Metadata.Name),
                GlyphsUrl = BuildGlyphsTemplateUrl(context, service.Metadata.Name),
                ServiceUrl = BuildServiceUrl(context, service.Metadata.Name),
                TileLimits = StyleUrlContext.From(context).TileLimits
            };

            string styleJson;
            if (layers.Count == 1)
            {
                styleJson = VectorTileStyleComposer.Compose(options);
            }
            else
            {
                var styleLayers = new List<VectorTileStyleLayer>(layers.Count);
                foreach (var layer in layers)
                {
                    styleLayers.Add(new VectorTileStyleLayer(
                        layer.SourceLayer,
                        await ResolveVisibleStoredStyleAsync(context, layer.Resource, cancellationToken).ConfigureAwait(false),
                        layer.Resource.ReadGeometryType()));
                }

                styleJson = VectorTileStyleComposer.ComposeLayers(options, styleLayers);
            }

            stopwatch.Stop();
            scope.SetSuccess(layers.Count);
            scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);

            return Results.Content(styleJson, JsonContentType);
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

    // An empty result with AccessError set means every routable publication was denied: the caller
    // gets the same 499/403 as the service document, not a "no tiled layer" 404.
    // Layers are every readable publication in layer order, each with its tile layer name; Primary is the preferred one.
    private readonly record struct PrimaryVectorTilePublication(
        VectorTilePublicationDescriptor? Primary,
        IResult? AccessError,
        IReadOnlyList<VectorTileLayer> Layers);

    // The validated service, the snapshot it was resolved in and its primary tile publication, or
    // the service's validation error or the 499/403 its denied publications give.
    private readonly record struct ServicePrimary(
        MetadataV2Service? Service,
        MetadataV2GraphSnapshot? Snapshot,
        PrimaryVectorTilePublication Selection)
    {
        public VectorTilePublicationDescriptor? Primary => Selection.Primary;

        public IResult? Error => Selection.AccessError;
    }

    private static async Task<ServicePrimary> ResolveServicePrimaryAsync(
        HttpContext context, string serviceId, CancellationToken cancellationToken)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var serviceResult = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            MetadataV2ServiceProtocols.VectorTileServer,
            context,
            cancellationToken: cancellationToken);
        if (!serviceResult.IsValid)
        {
            return new ServicePrimary(null, null, new PrimaryVectorTilePublication(null, serviceResult.ErrorResult, []));
        }

        var service = serviceResult.Service!;
        var snapshot = await context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var selection = await ResolvePrimaryVectorTilePublicationAsync(
            snapshot, service, context, cancellationToken).ConfigureAwait(false);
        return new ServicePrimary(service, snapshot, selection);
    }

    private static async Task<PrimaryVectorTilePublication> ResolvePrimaryVectorTilePublicationAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var (visible, accessError) = await AccessPolicyHelpers.FilterAccessibleResourcesAsync(
            context,
            ResolveVectorTilePublications(snapshot, service, context),
            static publication => publication.Resource,
            service,
            AuthorizationOperation.Query,
            cancellationToken).ConfigureAwait(false);
        var served = await WithoutRefusedLayersAsync(context, visible, cancellationToken).ConfigureAwait(false);

        return new PrimaryVectorTilePublication(SelectPrimaryPublication(served), accessError, NameTileLayers(served));
    }

    // A layer refused to the caller is left out of the service's tiles and style. When every layer is refused they are
    // all kept, so the read itself answers 403.
    private static async Task<IReadOnlyList<VectorTilePublicationDescriptor>> WithoutRefusedLayersAsync(
        HttpContext context,
        IReadOnlyList<VectorTilePublicationDescriptor> visible,
        CancellationToken cancellationToken)
    {
        var readable = await CallerVisibleSchema.ReadableResourceIdsAsync(
            context, visible.Select(static descriptor => descriptor.Resource), cancellationToken).ConfigureAwait(false);
        return readable.Count == 0
            ? visible
            : [.. visible.Where(descriptor => readable.Contains(descriptor.Resource.Metadata.Id))];
    }

    // A resource published more than once in the service is one tile layer, from its preferred publication. A single
    // layer keeps the historical tile layer name; several are each named for their layer, made unique, in layer order.
    private static VectorTileLayer[] NameTileLayers(IReadOnlyList<VectorTilePublicationDescriptor> visible)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var layers = new List<VectorTileLayer>(visible.Count);
        foreach (var descriptor in visible
                     .GroupBy(static candidate => candidate.Resource.Metadata.Id, StringComparer.Ordinal)
                     .Select(static publications => SelectPrimaryPublication(publications)!)
                     .OrderBy(static candidate => candidate.Publication.LayerIndex ?? int.MaxValue)
                     .ThenBy(static candidate => candidate.Resource.Metadata.Name, StringComparer.Ordinal))
        {
            var baseName = string.IsNullOrWhiteSpace(descriptor.Resource.Metadata.Name)
                ? VectorTileStyleComposer.DefaultSourceLayerName
                : descriptor.Resource.Metadata.Name;
            var name = baseName;
            for (var suffix = 2; !used.Add(name); suffix++)
            {
                name = $"{baseName}_{suffix.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            }

            layers.Add(new VectorTileLayer(descriptor, name));
        }

        return layers is [var only]
            ? [only with { SourceLayer = VectorTileStyleComposer.DefaultSourceLayerName }]
            : [.. layers];
    }

    private static VectorTilePublicationDescriptor? SelectPrimaryPublication(IEnumerable<VectorTilePublicationDescriptor> visible)
    {
        VectorTilePublicationDescriptor? best = null;
        foreach (var candidate in visible)
        {
            if (best is null || IsPreferredPublication(candidate.Publication, best.Publication))
            {
                best = candidate;
            }
        }

        return best;
    }

    private static int? ResolveStorageLayerId(MetadataV2GraphSnapshot snapshot, VectorTilePublicationDescriptor primary)
        => snapshot.ResolveStorageLayerId(primary.Publication)
            ?? snapshot.ResolveStorageLayerId(primary.Resource)
            ?? primary.Publication.LayerIndex;

    // A generation address follows one layer's edits, so only a single-layer service's tiles are generation-addressed.
    private static TileGenerationTarget? GenerationTarget(MetadataV2GraphSnapshot snapshot, IReadOnlyList<VectorTileLayer> layers)
        => layers is [var only] && ResolveStorageLayerId(snapshot, only.Descriptor) is int storageLayerId
            ? new TileGenerationTarget(snapshot, only.Descriptor.Publication, storageLayerId)
            : null;

    private static bool IsPreferredPublication(
        MetadataV2Layer candidate,
        MetadataV2Layer current)
    {
        var candidateIsVector = candidate.PublicationType == MetadataV2LayerType.EsriVectorTileLayer;
        var currentIsVector = current.PublicationType == MetadataV2LayerType.EsriVectorTileLayer;
        if (candidateIsVector != currentIsVector)
        {
            return candidateIsVector;
        }

        if (candidate.IsPrimary != current.IsPrimary)
        {
            return candidate.IsPrimary;
        }

        var candidateIndex = candidate.LayerIndex ?? int.MaxValue;
        var currentIndex = current.LayerIndex ?? int.MaxValue;
        return candidateIndex < currentIndex;
    }

    // The stored style without layers or properties that read a field withheld from this caller. The withheld fields come
    // first: resolving them answers 403 for a refused layer, whether or not it has a stored style.
    private static async Task<string?> ResolveVisibleStoredStyleAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        var withheld = await StyleDocumentWithheldFields.ResolveAsync(context, resource, cancellationToken).ConfigureAwait(false);
        var stored = await ResolveStoredMapLibreStyleAsync(context, resource, cancellationToken).ConfigureAwait(false);
        return stored is null ? null : StyleDocumentWithheldFields.WithoutWithheldMapLibre(stored, withheld);
    }

    private static async Task<string?> ResolveStoredMapLibreStyleAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<IOgcStyleProjection>() is not { } projection)
        {
            return null;
        }

        var stylesheet = await projection
            .GetAssociatedStylesheetAsync(
                resource.Metadata.Id, LayerStyleIds.Of(resource), OgcStyleEncoding.GlStyle, cancellationToken)
            .ConfigureAwait(false);

        return stylesheet?.Content;
    }

    private static string BuildServiceUrl(HttpContext context, string serviceName)
        => GeoServicesServiceUrls.Requested(context, serviceName, "VectorTileServer");

    private static string BuildTileTemplateUrl(HttpContext context, string serviceName)
        => $"{BuildServiceUrl(context, serviceName)}/tile/{{z}}/{{y}}/{{x}}.pbf";

    private static string BuildSpriteBaseUrl(HttpContext context, string serviceName)
        => $"{BuildServiceUrl(context, serviceName)}/resources/sprites/sprite";

    private static string BuildGlyphsTemplateUrl(HttpContext context, string serviceName)
        => $"{BuildServiceUrl(context, serviceName)}/resources/fonts/{{fontstack}}/{{range}}.pbf";

    private static async Task<IResult> HandleGetSpriteResource(HttpContext context, string spriteResource)
    {
        var serviceError = await ValidateVectorTileServiceAsync(context);
        if (serviceError is not null)
        {
            return serviceError;
        }

        switch (spriteResource)
        {
            case "sprite.json":
            case "sprite@2x.json":
                return Results.Content(
                    VectorTileEmbeddedAssets.SpriteIndexJson,
                    VectorTileEmbeddedAssets.SpriteJsonContentType);

            case "sprite.png":
            case "sprite@2x.png":
                return Results.Bytes(
                    VectorTileEmbeddedAssets.GetSpritePng(),
                    VectorTileEmbeddedAssets.SpritePngContentType);

            default:
                return StandardErrorHelpers.CreateNotFound(
                    context,
                    $"Sprite resource '{spriteResource}' is not available.");
        }
    }

    // A font stack with no served font, or a range that is not bundled, is not-found rather than an empty glyph stack.
    private static async Task<IResult> HandleGetGlyphRange(HttpContext context, string fontstack, string range)
    {
        var serviceError = await ValidateVectorTileServiceAsync(context);
        if (serviceError is not null)
        {
            return serviceError;
        }

        if (BundledGlyphs.FindGlyphPbf(fontstack, range) is not { } glyphPbf)
        {
            return StandardErrorHelpers.CreateNotFound(
                context,
                $"Glyph range '{range}' is not available for fontstack '{fontstack}'.");
        }

        return Results.Bytes(glyphPbf, BundledGlyphs.PbfContentType);
    }

    private static async Task<IResult?> ValidateVectorTileServiceAsync(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);

        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var serviceResult = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            MetadataV2ServiceProtocols.VectorTileServer,
            context,
            cancellationToken: cancellationToken);

        return serviceResult.IsValid ? null : serviceResult.ErrorResult;
    }
}

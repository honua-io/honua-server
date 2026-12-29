// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Read-only GeoServices REST VectorTileServer surface; anonymous by design. The
// service-name route resolves the GeoServices service by NAME (not a numeric layer
// id) via ValidateServiceV2Async, mirroring MapServer. GET + POST share the metadata
// handler because GSR clients hydrate service metadata by POSTing {"f":"json"}.
//
// This is the metadata FOUNDATION: the tile / resources / tileMap routes are
// declared here but their handlers live in partial files (*.Tile.cs / *.Resources.cs /
// *.TileMap.cs) so the parallel wave can fill them in WITHOUT
// editing this file. The foundation stubs them as HTTP 501.

using System.Diagnostics;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.VectorTileServer.Models;
using Honua.Protocols.GeoServices.VectorTileServer.Services;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.GeoServices.VectorTileServer;

internal static partial class VectorTileServerEndpoints
{
    private const string JsonContentType = "application/json";

    public static IEndpointRouteBuilder MapVectorTileServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/rest/services/{serviceId}/VectorTileServer",
                static (HttpContext context, CancellationToken cancellationToken) => HandleGetServiceMetadata(context))
            .WithDisplayName("Get VectorTileServer Service Metadata")
            .WithName("GetVectorTileServerMetadata")
            .WithSummary("Get VectorTileServer service metadata")
            .WithDescription("Returns GeoServices REST VectorTileServer service metadata including the WebMercatorQuad tileInfo descriptor")
            .WithTags("VectorTileServer")
            .AllowAnonymous()
            .CacheOutput("ServiceMetadata")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument);

        // GSR clients hydrate metadata by POSTing {"f":"json"}; mirror the GET form so
        // discovery succeeds. Anonymous by design and without the CacheOutput companion,
        // matching the MapServer metadata POST variant.
        endpoints.MapPost("/rest/services/{serviceId}/VectorTileServer",
                static (HttpContext context, CancellationToken cancellationToken) => HandleGetServiceMetadata(context))
            .WithDisplayName("Get VectorTileServer Service Metadata (POST)")
            .WithName("GetVectorTileServerMetadataPost")
            .WithSummary("Get VectorTileServer service metadata using POST")
            .WithDescription("Returns GeoServices REST VectorTileServer service metadata including the WebMercatorQuad tileInfo descriptor")
            .WithTags("VectorTileServer")
            .AllowAnonymous();

        MapTileEndpoints(endpoints);
        MapResourcesEndpoints(endpoints);
        MapTileMapEndpoints(endpoints);

        return endpoints;
    }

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
            HonuaTelemetry.Protocols.VectorTileServer,
            "*");
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "get-service-metadata");
        var stopwatch = Stopwatch.StartNew();

        try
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
                return serviceResult.ErrorResult!;
            }

            var service = serviceResult.Service!;
            var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

            var publications = ResolveVectorTilePublications(snapshot, service, context);

            var (visiblePublications, accessError) = await AccessPolicyHelpers.FilterAccessibleResourcesAsync(
                context,
                publications,
                static publication => publication.Resource,
                service,
                AuthorizationOperation.Metadata,
                cancellationToken).ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            var servedPublications = await WithoutRefusedLayersAsync(
                context, visiblePublications, cancellationToken).ConfigureAwait(false);
            var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value;
            var transformService = context.RequestServices.GetService<ICoordinateTransformService>()
                ?? new WellKnownCoordinateTransformService();
            var response = await BuildMetadataResponseAsync(
                service,
                servedPublications,
                limitsOptions.Tiles.MaxTileZoom,
                transformService,
                cancellationToken).ConfigureAwait(false);
            var generation = await TileGeneration.AdvertiseAsync(
                context, GenerationTarget(snapshot, NameTileLayers(servedPublications)), cancellationToken).ConfigureAwait(false);
            response = response with { Tiles = [TileGeneration.Address(VectorTileServerMetadataResponse.RelativeTileTemplate, generation)] };

            stopwatch.Stop();
            scope.SetSuccess(servedPublications.Count);
            scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);

            return Results.Json(response, VectorTileServerJsonContext.Default.VectorTileServerMetadataResponse, contentType: JsonContentType);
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

    private sealed record VectorTilePublicationDescriptor(
        MetadataV2Layer Publication,
        MetadataV2Object Resource);

    // SourceLayer is the layer's name inside each tile and the style's source-layer for it.
    private sealed record VectorTileLayer(VectorTilePublicationDescriptor Descriptor, string SourceLayer)
    {
        public MetadataV2Object Resource => Descriptor.Resource;
    }

    private static VectorTilePublicationDescriptor[] ResolveVectorTilePublications(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        HttpContext context)
    {
        var descriptors = new List<VectorTilePublicationDescriptor>();
        foreach (var publication in TenantScopeHelpers.FilterVisiblePublications(
                     context, snapshot, snapshot.Index.PublicationsByService[service.Metadata.Id]))
        {
            var resource = snapshot.ResolveResource(publication);
            if (!snapshot.IsRoutable(publication, ServiceProtocols.VectorTileServer))
            {
                continue;
            }

            descriptors.Add(new VectorTilePublicationDescriptor(publication, resource!));
        }

        return [.. descriptors];
    }

    private static async Task<VectorTileServerMetadataResponse> BuildMetadataResponseAsync(
        MetadataV2Service service,
        IReadOnlyList<VectorTilePublicationDescriptor> publications,
        int maxTileZoom,
        ICoordinateTransformService transformService,
        CancellationToken cancellationToken)
    {
        var tileInfo = VectorTileServerTileInfoBuilder.Build(maxTileZoom);
        var minLod = tileInfo.Lods is { Length: > 0 } lods ? lods[0].Level : 0;
        var maxLod = tileInfo.Lods is { Length: > 0 } maxLods ? maxLods[^1].Level : 0;

        // The extent is reported in the tiling scheme's spatial reference, not the service's:
        // clients discard an extent whose spatial reference differs from tileInfo's.
        var extent = await VectorTileServerExtentResolver.ResolveAsync(
            publications.Select(static publication => publication.Resource),
            service.SpatialReference,
            tileInfo.SpatialReference!,
            transformService,
            cancellationToken).ConfigureAwait(false);

        return new VectorTileServerMetadataResponse
        {
            Name = service.EffectivePublicName,
            TileInfo = tileInfo,
            MinLod = minLod,
            MaxLod = maxLod,
            FullExtent = extent,
            InitialExtent = extent
        };
    }

    private static bool TryValidateMetadataFormat(IQueryCollection query, out string? error)
    {
        error = null;
        if (!query.TryGetValue("f", out var formatValues))
        {
            return true;
        }

        var format = formatValues.ToString();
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
}

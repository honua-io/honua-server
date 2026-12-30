// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Styling;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Server.Features.Protocols.Tiles;

internal static partial class TileJsonEndpoints
{
    private const string TileJsonVersion = "3.0.0";
    private const string TileScheme = "xyz";
    private const string JsonContentType = "application/json";
    private const string FeatureServerProtocolName = "FeatureServer";

    private static partial class Log
    {
        [LoggerMessage(
            Level = LogLevel.Warning,
            Message = "Failed to read spatial extent for TileJSON layer {LayerId}; omitting bounds.")]
        public static partial void ExtentReadFailed(ILogger logger, int layerId, Exception exception);
    }

    public static IEndpointRouteBuilder MapTileJsonEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/tiles/{layerId:int}/tile.json", HandleGetTileJson)
            .WithDisplayName("Get TileJSON Metadata")
            .WithName("GetTileJson")
            .WithSummary("Get TileJSON metadata for a layer")
            .WithDescription("Returns TileJSON 3.0 metadata for MapLibre client configuration")
            .WithTags("Tiles")
            .CacheOutput("TileJson")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .WithETag()
            .Produces<TileJsonResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        return endpoints;
    }

    private static async Task<IResult> HandleGetTileJson(
        int layerId,
        HttpContext context,
        [FromServices] IFeatureReader featureReader,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        CancellationToken cancellationToken)
    {
        // Tiles is not a GSR protocol surface: unlike GeoServices /rest, layer-not-found
        // must be a real HTTP 404 with a problem+json body, not a 200-wrapped GeoServices
        // error envelope.
        var layerValidation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId,
            LayerValidationHelpers.ValidationProtocol.ProblemJson,
            requiredProtocol: FeatureServerProtocolName,
            cancellationToken: cancellationToken);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }
        var resource = layerValidation.Resource!;
        var publication = layerValidation.Publication!;
        if (layerValidation.Snapshot is { } validated && TileFeatureProviderResolver.NumberLeadsToAnotherDataset(validated, publication, resource))
        {
            return ProblemDetailsHelpers.CreateProblem(
                context,
                "about:blank",
                StatusCodes.Status404NotFound,
                "Not Found",
                $"Layer '{resource.Metadata.Name}' is not bound to a storage layer.");
        }

        var extentLayerId = ResolveExtentStorageLayerId(layerValidation.Snapshot, publication, resource, layerId);
        var publicLayerId = SharedLayerName.PublicNumber(layerValidation.Snapshot, publication, layerId);

        var tileLimits = limitsOptions.Value.Tiles;
        var minZoom = Math.Max(0, tileLimits.MinTileZoom);
        var maxZoom = Math.Max(minZoom, tileLimits.MaxTileZoom);

        var layerReader = await ResolveSourceReaderAsync(context, layerValidation.ToServiceLayer(), cancellationToken);
        using var layerScope = LayerDefinitionFilterScope.Push(publication);
        var extent = await TryReadExtentAsync(
            context,
            (resource, layerReader, featureReader, extentLayerId),
            cancellationToken).ConfigureAwait(false);
        var bounds = extent.HasValue ? ToTileBounds(extent.Value, maxZoom) : null;

        var center = bounds == null
            ? null
            : new[] { (bounds[0] + bounds[2]) / 2.0, (bounds[1] + bounds[3]) / 2.0, (double)minZoom };

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var generation = await TileGeneration.AdvertiseAsync(
            context,
            layerValidation.Snapshot is { } snapshot ? new TileGenerationTarget(snapshot, publication, extentLayerId) : null,
            cancellationToken).ConfigureAwait(false);
        var tilesUrl = TileGeneration.Address(
            BaseUrlResolver.PreserveToken(context.Request, $"{baseUrl}/tiles/{publicLayerId}/{{z}}/{{x}}/{{y}}.mvt"),
            generation);
        var styleUrl = BaseUrlResolver.PreserveToken(context.Request,
            $"{baseUrl}/api/styles/{Uri.EscapeDataString(publication.Metadata.Id)}.json");

        var callerResource = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken)
            .ConfigureAwait(false);
        var title = resource.Metadata.Title ?? resource.Metadata.Name;
        var description = resource.Metadata.Description;

        var response = new TileJsonResponse
        {
            TileJson = TileJsonVersion,
            Name = title,
            Description = description,
            Scheme = TileScheme,
            Tiles = [tilesUrl],
            MinZoom = minZoom,
            MaxZoom = maxZoom,
            Bounds = bounds,
            Center = center,
            VectorLayers = [BuildVectorLayer(callerResource, title, description, minZoom, maxZoom)],
            Style = styleUrl
        };

        return Results.Json(response, TileJsonContext.Default.TileJsonResponse, contentType: JsonContentType);
    }

    internal static int ResolveExtentStorageLayerId(
        MetadataV2GraphSnapshot? snapshot,
        MetadataV2Layer publication,
        MetadataV2Object? resource,
        int routeLayerId)
    {
        var storageLayerId = snapshot?.ResolveStorageLayerId(publication, resource);
        return storageLayerId ?? publication.LayerIndex ?? routeLayerId;
    }

    // A single point (or a line along one axis) would advertise zero-width bounds; widen it to
    // one finest-zoom tile, as the OGC Tiles and WMTS discovery documents do. TileJSON clients
    // need west < east, so a dateline-crossing extent advertises the full longitude range.
    private static double[] ToTileBounds(FeatureExtent extent, int maxZoom)
    {
        var (west, south, east, north) = TileExtent.ExpandDegenerateAxes(
            (extent.MinX, extent.MinY, extent.MaxX, extent.MaxY), maxZoom);
        return west > east ? [-180, south, 180, north] : [west, south, east, north];
    }

    [RequiresPublishedLayerScope]
    private static async Task<FeatureExtent?> TryReadExtentAsync(
        HttpContext context,
        (MetadataV2Object Resource, IFeatureReader? LayerReader, IFeatureReader DefaultReader, int LayerId) source,
        CancellationToken cancellationToken)
    {
        try
        {
            return source.LayerReader is null
                ? await ResolveExtentAsync(source.Resource, source.LayerId, source.DefaultReader, cancellationToken).ConfigureAwait(false)
                : await source.LayerReader.GetExtentAsync(source.LayerId, CreateExtentQuery(source.Resource), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            !cancellationToken.IsCancellationRequested
            && ex is not OutOfMemoryException
            and not OperationCanceledException
            and not TimeoutException
            && ex.InnerException is not TimeoutException)
        {
            if (context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Honua.Server.Features.Protocols.Tiles.TileJsonEndpoints") is { } logger)
            {
                Log.ExtentReadFailed(logger, source.LayerId, ex);
            }

            return null;
        }
    }

    [RequiresPublishedLayerScope]
    private static async Task<FeatureExtent?> ResolveExtentAsync(
        MetadataV2Object resource,
        int layerId,
        IFeatureReader featureReader,
        CancellationToken cancellationToken)
    {
        var srid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var extent = await featureReader.GetExtentAsync(layerId, CreateExtentQuery(resource), cancellationToken);
        if (extent.HasValue)
        {
            return extent;
        }

        var bbox = resource.ReadBbox();
        if (bbox is not null && srid == SpatialReference.WGS84.Wkid)
        {
            return FeatureExtent.Create(bbox.West, bbox.South, bbox.East, bbox.North, SpatialReference.WGS84.Wkid);
        }

        return null;
    }

    // A live extent changes with the table and is filtered by the caller's row access, so no shared cache keeps it.
    private static async Task<IFeatureReader?> ResolveSourceReaderAsync(
        HttpContext context,
        MetadataV2ServiceLayerTriple? layer,
        CancellationToken cancellationToken)
    {
        var reader = await LayerFeatureReaders.ResolveSourceAsync(context.RequestServices, layer, cancellationToken).ConfigureAwait(false);
        if (reader is not null)
        {
            context.Response.Headers.CacheControl = "no-store";
        }

        return reader;
    }

    private static FeatureQuery CreateExtentQuery(MetadataV2Object resource)
        => new()
        {
            SpatialReferenceSrid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid,
            OutputSrid = SpatialReference.WGS84.Wkid
        };

    private static TileJsonVectorLayer BuildVectorLayer(
        MetadataV2Object resource,
        string title,
        string? description,
        int minZoom,
        int maxZoom)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var geometryField = resource.FindPrimaryGeometryField();
        foreach (var field in resource.VisibleSchemaFields())
        {
            if (geometryField is not null &&
                string.Equals(field.Name, geometryField.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            fields[field.Name] = string.IsNullOrWhiteSpace(field.Description)
                ? MapFieldTypeName(field.Type)
                : field.Description!;
        }

        var vectorDescription = string.IsNullOrWhiteSpace(description) ? title : description!;

        return new TileJsonVectorLayer
        {
            Id = StyleDefaults.SourceLayerName,
            Description = vectorDescription,
            MinZoom = minZoom,
            MaxZoom = maxZoom,
            Fields = fields
        };
    }

    private static string MapFieldTypeName(MetadataV2FieldType typeName)
    {
        return typeName switch
        {
            MetadataV2FieldType.String => "string",
            MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => "integer",
            MetadataV2FieldType.Double or MetadataV2FieldType.Float => "number",
            MetadataV2FieldType.Boolean => "boolean",
            MetadataV2FieldType.DateTime or MetadataV2FieldType.Date or MetadataV2FieldType.Time => "string",
            MetadataV2FieldType.Json => "object",
            MetadataV2FieldType.Binary => "binary",
            MetadataV2FieldType.Uuid => "string",
            _ => "string",
        };
    }
}

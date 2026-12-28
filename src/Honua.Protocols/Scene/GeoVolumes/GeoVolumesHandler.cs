// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Protocols.Scene.GeoVolumes;

internal static partial class GeoVolumesHandler
{
    private static readonly HashSet<string> ListQueryParameters =
        new(StringComparer.OrdinalIgnoreCase) { "f", "bbox", "bbox-crs", "limit", "offset" };

    private static readonly HashSet<string> CollectionQueryParameters =
        new(StringComparer.OrdinalIgnoreCase) { "f" };

    internal readonly record struct ListRequest
    {
        [FromQuery(Name = "f")] public string? Format { get; init; }
        [FromQuery(Name = "bbox")] public string? Bbox { get; init; }
        [FromQuery(Name = "bbox-crs")] public string? BboxCrs { get; init; }
        [FromQuery(Name = "limit")] public int? Limit { get; init; }
        [FromQuery(Name = "offset")] public int? Offset { get; init; }
    }

    internal readonly record struct CollectionRequest
    {
        [FromRoute(Name = "collectionId")] public string CollectionId { get; init; }
        [FromQuery(Name = "f")] public string? Format { get; init; }
    }

    private readonly record struct ListView(OgcPage Page, string OutputFormat);

    internal static async Task<IResult> ListCollectionsAsync(
        HttpContext context,
        [AsParameters] ListRequest request,
        [FromServices] ILoggerFactory loggerFactory)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context, request.Format, ListQueryParameters, out var outputFormat, out var formatError))
        {
            return formatError!;
        }

        var (page, pageError) = OgcOffsetPaging.Parse(
            request.Limit, request.Offset, OgcOffsetPaging.ResolveMaxLimit(context));
        if (pageError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, pageError);
        }

        var bboxResult = OgcBboxFilter.Parse(request.Bbox, request.BboxCrs);
        if (bboxResult.Error is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, bboxResult.Error);
        }

        var bbox = bboxResult.Filter;

        return await RunAsync(context, loggerFactory, async () =>
        {
            var matches = await FindMatchesAsync(context, bbox).ConfigureAwait(false);
            GeoVolumesEndpoints.RecordGeoVolumesResponse(context, GeoVolumesEndpoints.ResolveAccessTier(context));
            return OgcCommonUtilities.FormatMetadataResponse(
                BuildCollections(context, matches, new ListView(page, outputFormat)),
                GeoVolumesJsonContext.Default.GeoVolumeCollections,
                outputFormat,
                "3D containers");
        }).ConfigureAwait(false);
    }

    internal static async Task<IResult> GetCollectionAsync(
        HttpContext context,
        [AsParameters] CollectionRequest request,
        [FromServices] ILoggerFactory loggerFactory)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context, request.Format, CollectionQueryParameters, out var outputFormat, out var formatError))
        {
            return formatError!;
        }

        return await RunAsync(context, loggerFactory, async () =>
        {
            var (scene, denied) = await ReadableSceneCatalog
                .FindAsync(request.CollectionId, context, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context))
                .ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }

            var projection = new GeoVolumeCollectionProjection(context.RequestServices, BaseUrlResolver.GetBaseUrl(context));
            if (projection.TryProject(scene!.Value) is not { } collection)
            {
                return StandardErrorHelpers.CreateNotFound(context, "The scene is not available as a 3D GeoVolume.");
            }

            var tier = scene.Value.AccessPolicy is not null ? SceneAccessTier.Protected : SceneAccessTier.Public;
            GeoVolumesEndpoints.RecordGeoVolumesResponse(context, tier);
            return DescribeCollection(context, collection, outputFormat);
        }).ConfigureAwait(false);
    }

    private static IResult DescribeCollection(HttpContext context, GeoVolumeCollection collection, string outputFormat)
    {
        var selfUrl = collection.Links.First(link => link.Rel == RelationTypes.Self).Href;
        var described = collection with
        {
            Links =
            [
                .. OgcCommonUtilities.BuildFormatLinks(
                    context.Request, selfUrl, outputFormat, OgcCommonUtilities.MetadataFormats, collection.Title),
                .. collection.Links.Where(link => link.Rel != RelationTypes.Self),
            ],
        };
        return OgcCommonUtilities.FormatMetadataResponse(
            described, GeoVolumesJsonContext.Default.GeoVolumeCollection, outputFormat, collection.Title);
    }

    private static async Task<GeoVolumeCollection[]> FindMatchesAsync(HttpContext context, OgcBboxFilter? bbox)
    {
        var scenes = await ReadableSceneCatalog
            .ListAsync(context, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context))
            .ConfigureAwait(false);
        var projection = new GeoVolumeCollectionProjection(context.RequestServices, BaseUrlResolver.GetBaseUrl(context));

        return scenes
            .Select(projection.TryProject)
            .OfType<GeoVolumeCollection>()
            .Where(collection => bbox is null || Intersects(bbox, collection.Extent.Spatial!.BoundingBox[0]))
            .ToArray();
    }

    private static bool Intersects(OgcBboxFilter filter, ImmutableArray<double> volume)
        => filter.IntersectsHorizontally(volume[0], volume[1], volume[3], volume[4])
            && filter.IntersectsVertically(volume[2], volume[5]);

    private static GeoVolumeCollections BuildCollections(HttpContext context, GeoVolumeCollection[] matches, ListView view)
    {
        var path = BaseUrlResolver.GetBaseUrl(context) + GeoVolumesEndpoints.CollectionsPath;
        var returned = matches.Skip(view.Page.Offset).Take(view.Page.Limit).ToImmutableArray();
        return new GeoVolumeCollections
        {
            Collections = returned,
            NumberMatched = matches.Length,
            NumberReturned = returned.Length,
            Links =
            [
                .. OgcCommonUtilities.BuildFormatLinks(
                    context.Request, path, view.OutputFormat, OgcCommonUtilities.MetadataFormats, "3D containers"),
                .. OgcOffsetPaging.BuildPageLinks(
                    context.Request, new OgcPagedResult(path, view.OutputFormat, matches.Length), view.Page),
            ],
        };
    }

    private static async Task<IResult> RunAsync(
        HttpContext context,
        ILoggerFactory loggerFactory,
        Func<Task<IResult>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        // Endpoint boundary: every other failure becomes a logged 500 that carries no exception text.
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            Log.ReadFailed(loggerFactory.CreateLogger(typeof(GeoVolumesHandler).FullName!), ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "Failed to read 3D containers.");
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 8417, Level = LogLevel.Error, Message = "Reading 3D GeoVolumes containers failed.")]
        public static partial void ReadFailed(ILogger logger, Exception exception);
    }
}

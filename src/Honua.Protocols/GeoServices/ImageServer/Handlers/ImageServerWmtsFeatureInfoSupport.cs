// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal readonly record struct WmtsFeatureInfoQuery
{
    public required IMetadataV2GraphProvider GraphProvider { get; init; }
    public required IRasterStore RasterStore { get; init; }
    public required int LayerId { get; init; }
    public string? PublicationId { get; init; }
    public required double WorldX { get; init; }
    public required double WorldY { get; init; }
    public required int LocationSrid { get; init; }
    public DateTimeOffset? Timestamp { get; init; }
    public DateTimeOffset? TimeStart { get; init; }
    public string? MosaicRule { get; init; }
}

internal readonly record struct WmtsLayerReference(int LayerId, string? PublicationId);

internal static class ImageServerWmtsFeatureInfoSupport
{
    public static ImageServerV2Lookups.ResolvedImageLayer? FindLayer(
        MetadataV2GraphSnapshot snapshot, WmtsLayerReference layer, HttpContext context)
        => layer.PublicationId is null
            ? ImageServerV2Lookups.FindByStorageLayerId(snapshot, layer.LayerId, context)
            : ImageServerV2Lookups.FindByPublicationId(snapshot, layer.PublicationId, context);

    public static async Task<(PixelValueResult? Pixel, IResult? Error)> ResolvePixelAsync(
        HttpContext context,
        WmtsFeatureInfoQuery request,
        CancellationToken cancellationToken)
    {
        var snapshot = await request.GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (FindLayer(snapshot, new(request.LayerId, request.PublicationId), context) is not { } resolved)
        {
            return (null, null);
        }

        if (await ValidateFieldsAsync(context, (request, resolved.Resource), cancellationToken).ConfigureAwait(false) is { } maskError)
        {
            return (null, maskError);
        }

        var mergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, request.MosaicRule);
        var selected = await request.RasterStore.QueryRastersAsync(
            request.LayerId,
            new RasterSelectionQuery
            {
                Geometry = ImageServerMosaicHelpers.CreatePointGeometry(request.WorldX, request.WorldY),
                GeometrySrid = request.LocationSrid,
                Timestamp = request.Timestamp,
                TimeStart = request.TimeStart,
            },
            cancellationToken).ConfigureAwait(false);

        if (selected.Length > 0)
        {
            return (await IdentifySelectedAsync(request, (selected, mergeStrategy), cancellationToken).ConfigureAwait(false), null);
        }

        var cog = await ImageServerCogIdentify.TryReadAsync(
            context,
            new ImageServerCogIdentifyRequest(new(snapshot, resolved.Publication, []), request.WorldX, request.WorldY) { Srid = request.LocationSrid },
            cancellationToken).ConfigureAwait(false);
        return cog?.Refusal is { } cogRefusal ? (null, cogRefusal) : (cog?.Pixel, null);
    }

    private static Task<IResult?> ValidateFieldsAsync(
        HttpContext context,
        (WmtsFeatureInfoQuery Request, MetadataV2Object? Resource) target,
        CancellationToken cancellationToken)
    {
        _ = ImageServerMosaicRule.TryParse(target.Request.MosaicRule, out var mosaicRule, out _, out _);
        return ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
            context,
            target.Resource,
            (target.Request.Timestamp, target.Request.TimeStart, mosaicRule),
            "GetFeatureInfo references a masked catalog field.",
            cancellationToken);
    }

    private static async Task<PixelValueResult?> IdentifySelectedAsync(
        WmtsFeatureInfoQuery request,
        (RasterInfo[] Rasters, RasterMergeStrategy MergeStrategy) selection,
        CancellationToken cancellationToken)
        => selection.Rasters.Length == 1
            ? await request.RasterStore.IdentifyAsync(
                request.LayerId,
                selection.Rasters[0].Id,
                request.WorldX,
                request.WorldY,
                request.LocationSrid,
                cancellationToken: cancellationToken).ConfigureAwait(false)
            : await request.RasterStore.IdentifyMosaicAsync(
                request.LayerId,
                selection.Rasters.Select(static r => r.Id).ToArray(),
                selection.MergeStrategy,
                request.WorldX,
                request.WorldY,
                request.LocationSrid,
                cancellationToken: cancellationToken).ConfigureAwait(false);
}

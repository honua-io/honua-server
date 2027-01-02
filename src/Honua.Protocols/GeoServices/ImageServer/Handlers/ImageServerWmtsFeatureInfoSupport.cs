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
            return (null, ImageServerWmtsHandler.CreateExceptionReport(
                "InvalidParameterValue", "layer", "Layer not found.", StatusCodes.Status404NotFound));
        }

        if (!ImageServerMosaicRule.TryParse(request.MosaicRule, out var mosaicRule, out var ruleError, out var ruleNotImplemented))
        {
            return (null, ruleNotImplemented
                ? CreateUnsupportedMosaicRuleError(ruleError)
                : CreateBadMosaicRuleError(ruleError));
        }

        if (await ValidateFieldsAsync(context, (request, resolved.Resource, mosaicRule), cancellationToken).ConfigureAwait(false) is { } maskError)
        {
            return (null, maskError);
        }

        return await QueryAndIdentifyAsync(
            context, (request, snapshot, resolved, mosaicRule), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(PixelValueResult? Pixel, IResult? Error)> QueryAndIdentifyAsync(
        HttpContext context,
        (WmtsFeatureInfoQuery Request, MetadataV2GraphSnapshot Snapshot, ImageServerV2Lookups.ResolvedImageLayer Resolved, ImageServerMosaicRule MosaicRule) input,
        CancellationToken cancellationToken)
    {
        var (request, snapshot, resolved, mosaicRule) = input;
        var isLockRaster = mosaicRule.Method == MosaicMethod.LockRaster;
        var selected = await request.RasterStore.QueryRastersAsync(
            request.LayerId,
            new RasterSelectionQuery
            {
                Geometry = ImageServerMosaicHelpers.CreatePointGeometry(request.WorldX, request.WorldY),
                GeometrySrid = request.LocationSrid,
                Timestamp = isLockRaster ? null : request.Timestamp,
                TimeStart = isLockRaster ? null : request.TimeStart,
            },
            cancellationToken).ConfigureAwait(false);
        selected = mosaicRule.RestrictToLockedRasters(selected);

        if (mosaicRule.Method == MosaicMethod.Unsupported && selected.Length > 1)
        {
            return (null, CreateUnsupportedMosaicRuleError("mosaicRule mosaicMethod is not implemented on this service."));
        }

        if (selected.Length > 0)
        {
            var mergeStrategy = mosaicRule.Operation ?? ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, mosaicRule: null);
            return (await IdentifySelectedAsync(request, (selected, mergeStrategy, mosaicRule), cancellationToken).ConfigureAwait(false), null);
        }

        var cog = await ImageServerCogIdentify.TryReadAsync(
            context,
            new ImageServerCogIdentifyRequest(new(snapshot, resolved.Publication, []), request.WorldX, request.WorldY)
            {
                Srid = request.LocationSrid,
                LockRasterIds = mosaicRule.RestrictedRasterIds,
            },
            cancellationToken).ConfigureAwait(false);
        return cog?.Refusal is { } cogRefusal ? (null, cogRefusal) : (cog?.Pixel, null);
    }

    private static IResult CreateBadMosaicRuleError(string message)
        => ImageServerWmtsHandler.CreateExceptionReport(
            "InvalidParameterValue",
            "mosaicRule",
            message,
            StatusCodes.Status400BadRequest);

    private static IResult CreateUnsupportedMosaicRuleError(string message)
        => ImageServerWmtsHandler.CreateExceptionReport(
            "OperationNotSupported",
            "mosaicRule",
            message,
            StatusCodes.Status501NotImplemented);

    private static Task<IResult?> ValidateFieldsAsync(
        HttpContext context,
        (WmtsFeatureInfoQuery Request, MetadataV2Object? Resource, ImageServerMosaicRule MosaicRule) target,
        CancellationToken cancellationToken)
        => ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
            context,
            target.Resource,
            (target.Request.Timestamp, target.Request.TimeStart, target.MosaicRule),
            "GetFeatureInfo references a masked catalog field.",
            cancellationToken);

    private static async Task<PixelValueResult?> IdentifySelectedAsync(
        WmtsFeatureInfoQuery request,
        (RasterInfo[] Rasters, RasterMergeStrategy MergeStrategy, ImageServerMosaicRule MosaicRule) selection,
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
                ordering: selection.MosaicRule.ToOrdering(),
                attributeSort: selection.MosaicRule.ToAttributeSort(),
                cancellationToken: cancellationToken).ConfigureAwait(false);
}

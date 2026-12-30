// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

// The publication whose service document is being described, in the snapshot it was resolved
// from, with the raster_data rasters already found for it.
internal sealed record ImageServerCogLayer(MetadataV2GraphSnapshot Snapshot, MetadataV2Layer Publication, RasterInfo[] PostgisRasters);

// The rasters a COG-only layer is described from, or the refusal its tiles would also give.
internal sealed record ImageServerCogResolution(RasterInfo[] Rasters, IResult? Refusal)
{
    public bool FromCogs { get; init; }
}

// Describes a layer whose imagery is only registered cloud COGs as rasters, so the service
// document reports the COG grid the tile route serves. Registrations bind by storage layer id
// exactly as the tile fallback does, and only scanned registrations have a grid to report.
internal static class ImageServerCogRasters
{
    public const string Entitlement = "raster.cloud-cog-serving";

    // exportImage composes the COG tiles and identify and getSamples read their samples (the Image
    // capability); computeStatisticsHistograms and legend read the COGs' coarsest overviews.
    public const string Capabilities = "Image,Metadata,Statistics";

    // raster_data rasters win; COGs describe the layer only when it has none. Registered COG ids
    // are not raster_data rows, so the caller skips raster_data statistics when FromCogs is set.
    public static async Task<ImageServerCogResolution> ResolveAsync(
        HttpContext context, ImageServerCogLayer layer, CancellationToken cancellationToken)
    {
        if (layer.PostgisRasters.Length > 0)
        {
            return new ImageServerCogResolution(layer.PostgisRasters, null);
        }

        var rasters = await ListAsync(context, layer, cancellationToken).ConfigureAwait(false);
        var refusal = rasters.Length > 0 && !IsEntitled(context) ? PaymentRequired(context) : null;
        return new ImageServerCogResolution(rasters, refusal) { FromCogs = true };
    }

    private const double MaxMercatorLatitude = SpatialConstants.WebMercatorMaxLatitude;

    public static async Task<RasterInfo[]> ListAsync(HttpContext context, ImageServerCogLayer layer, CancellationToken cancellationToken)
    {
        var registrations = await ListScannedAsync(context, layer, cancellationToken).ConfigureAwait(false);
        var rasters = registrations.Select(Describe).ToArray();
        return await NormalizeMixedProjectionRastersAsync(context, rasters, cancellationToken).ConfigureAwait(false);
    }

    // Unions mixed-CRS COGs into one shared CRS so the service envelope covers every scanned file
    // rather than dropping files whose projection differs from the newest registration.
    private static async Task<RasterInfo[]> NormalizeMixedProjectionRastersAsync(
        HttpContext context,
        RasterInfo[] rasters,
        CancellationToken cancellationToken)
    {
        if (rasters.Length <= 1)
        {
            return rasters;
        }

        var firstSrid = NormalizeCogSrid(rasters[0].Srid);
        if (rasters.All(raster => NormalizeCogSrid(raster.Srid) == firstSrid))
        {
            return rasters;
        }

        int[] targetSrids = firstSrid == 4326 ? [4326] : [3857, 4326];
        RasterInfo[]? bestPartial = null;
        foreach (var targetSrid in targetSrids)
        {
            var projected = await ProjectRastersToTargetSridAsync(context, (rasters, targetSrid), cancellationToken)
                .ConfigureAwait(false);
            if (projected.Length == rasters.Length)
            {
                return projected;
            }

            if (bestPartial is null || projected.Length > bestPartial.Length)
            {
                bestPartial = projected;
            }
        }

        return bestPartial is { Length: > 0 }
            ? bestPartial
            : rasters.Where(raster => NormalizeCogSrid(raster.Srid) == firstSrid).ToArray();
    }

    private static async Task<RasterInfo[]> ProjectRastersToTargetSridAsync(
        HttpContext context,
        (RasterInfo[] Rasters, int TargetSrid) request,
        CancellationToken cancellationToken)
    {
        var projected = new List<RasterInfo>(request.Rasters.Length);
        foreach (var raster in request.Rasters)
        {
            var reprojected = await TryProjectRasterAsync(context, (raster, request.TargetSrid), cancellationToken)
                .ConfigureAwait(false);
            if (reprojected is { } entry)
            {
                projected.Add(entry);
            }
        }

        return [.. projected];
    }

    private static async Task<RasterInfo?> TryProjectRasterAsync(
        HttpContext context,
        (RasterInfo Raster, int TargetSrid) request,
        CancellationToken cancellationToken)
    {
        if (request.Raster.Extent is not { } extent)
        {
            return null;
        }

        var fromSrid = NormalizeCogSrid(extent.Srid ?? request.Raster.Srid);
        if (fromSrid <= 0)
        {
            return null;
        }

        if (fromSrid == request.TargetSrid)
        {
            return request.Raster with { Srid = request.TargetSrid, Extent = extent with { Srid = request.TargetSrid } };
        }

        var transformed = await TryTransformExtentAsync(context, (extent, fromSrid, request.TargetSrid), cancellationToken)
            .ConfigureAwait(false);
        return transformed is { } box
            ? request.Raster with
            {
                Srid = request.TargetSrid,
                Extent = box,
                GeoTransform = BuildNorthUpGeoTransform(box, request.Raster.Width, request.Raster.Height),
            }
            : null;
    }

    private static async Task<RasterExtent?> TryTransformExtentAsync(
        HttpContext context,
        (RasterExtent Extent, int FromSrid, int TargetSrid) request,
        CancellationToken cancellationToken)
    {
        if (TryTransformInMemory(request) is { } inMemory)
        {
            return inMemory;
        }

        if (request.FromSrid == 4326 && request.TargetSrid == 3857)
        {
            // Geographic boxes beyond Web Mercator latitude limits fall back to EPSG:4326.
            return null;
        }

        return await TryTransformWithFootprintAsync(context, request, cancellationToken).ConfigureAwait(false)
            ?? await TryTransformWithServiceAsync(context, request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RasterExtent?> TryTransformWithFootprintAsync(
        HttpContext context,
        (RasterExtent Extent, int FromSrid, int TargetSrid) request,
        CancellationToken cancellationToken)
    {
        var footprint = context.RequestServices.GetService<ICogFootprintTransformer>();
        if (footprint is null)
        {
            return null;
        }

        var transformed = await footprint
            .TransformFootprintAsync(request.Extent with { Srid = request.FromSrid }, request.TargetSrid, cancellationToken)
            .ConfigureAwait(false);
        return transformed is { } box && IsValidExtent(box)
            ? box with { Srid = request.TargetSrid }
            : null;
    }

    private static async Task<RasterExtent?> TryTransformWithServiceAsync(
        HttpContext context,
        (RasterExtent Extent, int FromSrid, int TargetSrid) request,
        CancellationToken cancellationToken)
    {
        var transformService = context.RequestServices.GetService<ICoordinateTransformService>();
        if (transformService is null)
        {
            return null;
        }

        var box = await transformService
            .TransformExtentAsync(
                request.Extent.XMin,
                request.Extent.YMin,
                request.Extent.XMax,
                request.Extent.YMax,
                request.FromSrid,
                request.TargetSrid,
                cancellationToken)
            .ConfigureAwait(false);
        if (box is not { } t)
        {
            return null;
        }

        var converted = new RasterExtent
        {
            XMin = t.MinX,
            YMin = t.MinY,
            XMax = t.MaxX,
            YMax = t.MaxY,
            Srid = request.TargetSrid,
        };
        return IsValidExtent(converted) ? converted : null;
    }

    private static RasterExtent? TryTransformInMemory(
        (RasterExtent Extent, int FromSrid, int TargetSrid) request)
    {
        if (request.FromSrid == 4326 && request.TargetSrid == 3857
            && (request.Extent.YMin < -MaxMercatorLatitude || request.Extent.YMax > MaxMercatorLatitude))
        {
            return null;
        }

        if (!CoordinateTransformer.CanTransformInMemory(request.FromSrid, request.TargetSrid))
        {
            return null;
        }

        var box = CoordinateTransformer.TransformExtent(
            new SkiaMapRenderer.RenderExtent(
                request.Extent.XMin, request.Extent.YMin, request.Extent.XMax, request.Extent.YMax),
            request.FromSrid,
            request.TargetSrid);
        var result = new RasterExtent
        {
            XMin = box.MinX,
            YMin = box.MinY,
            XMax = box.MaxX,
            YMax = box.MaxY,
            Srid = request.TargetSrid,
        };
        return IsValidExtent(result) ? result : null;
    }

    private static int NormalizeCogSrid(int? srid)
        => srid is > 0
            ? (SpatialReferenceExtensions.IsWebMercatorSrid(srid.Value) ? 3857 : srid.Value)
            : 0;

    private static bool IsValidExtent(RasterExtent extent)
        => double.IsFinite(extent.XMin)
            && double.IsFinite(extent.YMin)
            && double.IsFinite(extent.XMax)
            && double.IsFinite(extent.YMax)
            && extent.XMax > extent.XMin
            && extent.YMax > extent.YMin;

    private static double[] BuildNorthUpGeoTransform(RasterExtent extent, int width, int height)
        =>
        [
            extent.XMin, (extent.XMax - extent.XMin) / width, 0,
            extent.YMax, 0, -(extent.YMax - extent.YMin) / height,
        ];

    // The scanned registrations bound to the publication, in store order (the tile route's order).
    public static Task<CogRegistration[]> ListScannedAsync(
        HttpContext context, ImageServerCogLayer layer, CancellationToken cancellationToken)
        => ListScannedAsync(context.RequestServices, layer, cancellationToken);

    public static async Task<CogRegistration[]> ListScannedAsync(
        IServiceProvider services, ImageServerCogLayer layer, CancellationToken cancellationToken)
    {
        var cogStore = services.GetService<ICogStore>();
        if (cogStore is null
            || layer.Snapshot.ResolveStorageLayerId(layer.Publication) is not { } storageLayerId
            || CogPublicationBinding.Resolve(layer.Snapshot, storageLayerId)?.Metadata.Id != layer.Publication.Metadata.Id)
        {
            return [];
        }

        var registrations = await cogStore.ListByLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        return registrations.Where(registration => registration.Metadata is { Width: > 0, Height: > 0 }).ToArray();
    }

    // The scanned registrations of a layer holding no raster_data rows. raster_data wins, as in
    // ResolveAsync, so a layer with both keeps its raster_data answers when a selection is empty.
    public static Task<CogRegistration[]> ListCogOnlyAsync(
        HttpContext context, ImageServerCogLayer layer, CancellationToken cancellationToken)
        => ListCogOnlyAsync(context.RequestServices, layer, cancellationToken);

    public static async Task<CogRegistration[]> ListCogOnlyAsync(
        IServiceProvider services, ImageServerCogLayer layer, CancellationToken cancellationToken)
    {
        var registrations = await ListScannedAsync(services, layer, cancellationToken).ConfigureAwait(false);
        if (registrations.Length == 0)
        {
            return registrations;
        }

        var rasterStore = services.GetService<IRasterStore>();
        return await HasStoredRastersAsync(rasterStore, (layer.Snapshot, layer.Publication), cancellationToken).ConfigureAwait(false)
            ? []
            : registrations;
    }

    public static async Task<bool> HasStoredRastersAsync(
        IRasterStore? rasterStore,
        (MetadataV2GraphSnapshot Snapshot, MetadataV2Layer Publication) layer,
        CancellationToken cancellationToken)
    {
        if (rasterStore is null
            || (layer.Snapshot.ResolveStorageLayerId(layer.Publication) ?? layer.Publication.LayerIndex) is not { } storageLayerId)
        {
            return false;
        }

        var primary = await rasterStore.GetPrimaryRasterInfoAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        return primary is not null;
    }

    public static IResult PaymentRequired(HttpContext context)
        => StandardErrorHelpers.CreatePaymentRequired(
            context,
            "COG Serving requires an active Pro entitlement. Install a license that includes 'raster.cloud-cog-serving'.",
            ["entitlement: " + Entitlement]);

    // Matches the tile route, which answers 402 for these layers without the entitlement.
    public static bool IsEntitled(HttpContext context)
        => context.RequestServices.GetService<ILicenseEntitlementService>()?.CheckEntitlement(Entitlement).IsActive ?? true;

    // GeoTransform is north-up: registration refuses rotated or sheared COGs.
    internal static RasterInfo Describe(CogRegistration registration)
    {
        var metadata = registration.Metadata ?? throw new ArgumentException("The COG has not been scanned.", nameof(registration));
        int? srid = metadata.Extent.Srid is > 0 ? metadata.Extent.Srid : metadata.Srid > 0 ? metadata.Srid : null;
        var extent = metadata.Extent with { Srid = srid };
        var noData = double.TryParse(metadata.NoData, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : (double?)null;
        return new RasterInfo
        {
            Id = registration.Id,
            LayerId = registration.LayerId,
            Name = registration.Name,
            Width = metadata.Width,
            Height = metadata.Height,
            BandCount = metadata.BandCount,
            PixelType = ToPostgisPixelType(metadata.PixelType),
            Srid = srid,
            NoDataValue = noData,
            HasUniformNoDataValue = noData is not null,
            Extent = extent,
            GeoTransform =
            [
                extent.XMin, (extent.XMax - extent.XMin) / metadata.Width, 0,
                extent.YMax, 0, -(extent.YMax - extent.YMin) / metadata.Height,
            ],
            CreatedAt = registration.CreatedAt,
            ModifiedAt = registration.MetadataScannedAt,
        };
    }

    // The COG scanner names sample types uint8/int16/float32; service info maps PostGIS codes.
    private static string ToPostgisPixelType(string pixelType) => pixelType switch
    {
        "uint8" => "8BUI",
        "int8" => "8BSI",
        "uint16" => "16BUI",
        "int16" => "16BSI",
        "uint32" => "32BUI",
        "int32" => "32BSI",
        "float32" => "32BF",
        "float64" => "64BF",
        _ => pixelType,
    };
}

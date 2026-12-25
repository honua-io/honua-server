// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Geometries;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using SkiaSharp;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicRasterSupport
{
    internal readonly record struct ResourceExtentLookup(
        MetadataV2Object Resource,
        int StorageLayerId);

    internal sealed class RasterMapRenderBudget
    {
        public bool AdmissionLeaseHeld { get; init; }

        public int CumulativeSources { get; private set; }

        public long CumulativeDbReadBytes { get; private set; }

        public void Record(int sources, long dbReadBytes)
        {
            CumulativeSources += sources;
            CumulativeDbReadBytes = CumulativeDbReadBytes > long.MaxValue - dbReadBytes
                ? long.MaxValue
                : CumulativeDbReadBytes + dbReadBytes;
        }
    }

    internal readonly record struct RasterMapRenderInput
    {
        public required int StorageLayerId { get; init; }
        public string? PublicationId { get; init; }
        public MetadataV2GraphSnapshot? Snapshot { get; init; }
        public required SkiaMapRenderer.RenderExtent Extent { get; init; }
        public required int RequestSrid { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public RasterMapRenderBudget? Budget { get; init; }
    }

    internal readonly record struct RasterMapRenderResult(byte[]? ImageBytes, IResult? ErrorResult);

    internal readonly record struct ResolvedExtent
    {
        public required double West { get; init; }
        public required double South { get; init; }
        public required double East { get; init; }
        public required double North { get; init; }
        public required int Srid { get; init; }
    }

    internal static bool IsRasterResource(MetadataV2Object resource)
        => resource.Type == MetadataV2ObjectType.RasterDataset;

    internal static bool ResourceHasGeometry(MetadataV2Object resource)
        => resource.ReadGeometryType() != MetadataV2GeometryType.None
            || resource.FindPrimaryGeometryField() is not null;

    internal static bool IsRenderableResource(MetadataV2Object resource)
        => ResourceHasGeometry(resource) || IsRasterResource(resource);

    internal static async Task<ResolvedExtent?> TryResolveResourceExtentAsync(
        HttpContext context,
        ResourceExtentLookup lookup,
        CancellationToken cancellationToken)
    {
        var bbox = lookup.Resource.ReadBbox();
        if (bbox is not null)
        {
            return new ResolvedExtent
            {
                West = bbox.West,
                South = bbox.South,
                East = bbox.East,
                North = bbox.North,
                Srid = lookup.Resource.ReadSrid() ?? 4326
            };
        }

        if (!IsRasterResource(lookup.Resource))
        {
            return null;
        }

        return await TryResolvePostGisExtentAsync(context, lookup, cancellationToken).ConfigureAwait(false)
            ?? await TryResolveCogExtentAsync(context, lookup.StorageLayerId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ResolvedExtent?> TryResolvePostGisExtentAsync(
        HttpContext context,
        ResourceExtentLookup lookup,
        CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<IRasterStore>() is not { } rasterStore)
        {
            return null;
        }

        var info = await rasterStore.GetPrimaryRasterInfoAsync(lookup.StorageLayerId, cancellationToken)
            .ConfigureAwait(false);
        return info?.Extent is { } extent
            ? new ResolvedExtent
            {
                West = extent.XMin,
                South = extent.YMin,
                East = extent.XMax,
                North = extent.YMax,
                Srid = extent.Srid ?? lookup.Resource.ReadSrid() ?? 4326
            }
            : null;
    }

    internal static async Task<RasterMapRenderResult> TryRenderRasterMapLayerAsync(
        HttpContext context,
        RasterMapRenderInput input,
        CancellationToken cancellationToken)
    {
        var rasterStore = context.RequestServices.GetService<IRasterStore>();
        if (rasterStore is not null)
        {
            var envelopeWkb = CreateEnvelopeWkb(new Envelope(
                input.Extent.MinX, input.Extent.MaxX, input.Extent.MinY, input.Extent.MaxY));
            var selectedRasters = await rasterStore.QueryRastersAsync(
                input.StorageLayerId,
                new RasterSelectionQuery { Geometry = envelopeWkb, GeometrySrid = input.RequestSrid, OmitBandNoData = true },
                cancellationToken).ConfigureAwait(false);

            if (selectedRasters.Length > 0)
            {
                var (layerLease, admissionError) = TryAdmitSelectedRasters(context, input, selectedRasters);
                if (admissionError is not null)
                {
                    return new RasterMapRenderResult(null, admissionError);
                }

                using var layerLeaseScope = layerLease;
                var rasterQuery = BuildMapExportQuery(input, envelopeWkb);
                var result = await ExportSelectedRastersAsync(
                    rasterStore,
                    (input.StorageLayerId, selectedRasters, rasterQuery),
                    cancellationToken).ConfigureAwait(false);

                return new RasterMapRenderResult(result.Data.Length > 0 ? result.Data : null, null);
            }
        }

        return await TryRenderCogMapLayerAsync(context, input, cancellationToken).ConfigureAwait(false);
    }

    private static (RasterAdmissionDecision? Lease, IResult? Error) TryAdmitSelectedRasters(
        HttpContext context,
        RasterMapRenderInput input,
        RasterInfo[] selectedRasters)
    {
        var totalSources = (input.Budget?.CumulativeSources ?? 0) + selectedRasters.Length;
        var policy = context.RequestServices.GetService<IRasterAdmissionPolicy>();
        if (policy is null)
        {
            if (totalSources > RasterAdmissionOptions.DefaultMaxSources)
            {
                return (null, StandardErrorHelpers.CreatePayloadTooLarge(
                    context,
                    $"WMS raster render selected {totalSources.ToString(CultureInfo.InvariantCulture)} rasters, exceeding the synchronous limit of {RasterAdmissionOptions.DefaultMaxSources.ToString(CultureInfo.InvariantCulture)}."));
            }

            input.Budget?.Record(selectedRasters.Length, 0L);
            return (null, null);
        }

        var effectiveBands = selectedRasters.Max(static raster => Math.Max(1, raster.BandCount));
        var bytesPerSample = selectedRasters.Max(static raster =>
            RasterWorkEstimators.ResolveBytesPerSample(raster.PixelType));
        var layerEstimate = RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
        {
            Surface = RasterSurface.Wms,
            Operation = "get-map",
            Width = Math.Max(1, input.Width),
            Height = Math.Max(1, input.Height),
            Bands = effectiveBands,
            BytesPerSample = bytesPerSample,
            Sources = selectedRasters.Length,
            IncludesDatabaseRead = true
        });

        var priorDbReadBytes = input.Budget?.CumulativeDbReadBytes ?? 0L;
        var cumulativeDbReadBytes = priorDbReadBytes > long.MaxValue - layerEstimate.DbReadBytes
            ? long.MaxValue
            : priorDbReadBytes + layerEstimate.DbReadBytes;
        var cumulativeEstimate = RasterAdmissionHttpResults.EnrichFromHttpContext(
            context,
            layerEstimate with
            {
                Sources = totalSources,
                DbReadBytes = cumulativeDbReadBytes
            });

        var decision = input.Budget?.AdmissionLeaseHeld == true
            ? policy.Estimate(cumulativeEstimate)
            : policy.Admit(cumulativeEstimate);
        if (!decision.IsAdmitted)
        {
            return (null, RasterAdmissionHttpResults.ToHttpResult(context, decision));
        }

        input.Budget?.Record(selectedRasters.Length, layerEstimate.DbReadBytes);
        return (input.Budget?.AdmissionLeaseHeld == true ? null : decision, null);
    }

    internal static void DrawEncodedRaster(SKCanvas canvas, byte[] imageBytes, SKRect destination)
    {
        using var image = SKImage.FromEncodedData(imageBytes);
        if (image is null)
        {
            return;
        }

        canvas.DrawImage(image, destination, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
    }

    private static RasterQuery BuildMapExportQuery(RasterMapRenderInput input, byte[] envelopeWkb)
        => new()
        {
            ClipRegion = new RasterClipRegion { Geometry = envelopeWkb, Srid = input.RequestSrid },
            CoverClipExtent = true,
            OutputSrid = input.RequestSrid,
            OutputWidth = input.Width,
            OutputHeight = input.Height,
            OutputFormat = RasterFormat.PNG,
            ResamplingAlgorithm = ResamplingAlgorithm.Bilinear
        };

    private static Task<RasterResult> ExportSelectedRastersAsync(
        IRasterStore rasterStore,
        (int StorageLayerId, RasterInfo[] SelectedRasters, RasterQuery Query) export,
        CancellationToken cancellationToken)
        => export.SelectedRasters.Length == 1
            ? rasterStore.ExportImageAsync(
                export.StorageLayerId,
                export.SelectedRasters[0].Id,
                export.Query,
                cancellationToken)
            : rasterStore.ExportMosaicAsync(
                export.StorageLayerId,
                export.SelectedRasters.Select(static r => r.Id).ToArray(),
                RasterMergeStrategy.Newest,
                export.Query,
                RasterMosaicOrdering.AcquisitionNewest,
                cancellationToken: cancellationToken);

    private static byte[] CreateEnvelopeWkb(Envelope envelope)
    {
        var geometry = new GeometryFactory().ToGeometry(envelope);
        return new GeometryWkbWriter().Write(geometry);
    }

    private static byte[]? ResampleMercatorToGeographicPng(
        SKImage mercatorImage,
        CogMercatorExtent mercatorExtent,
        RasterMapRenderInput renderInput)
    {
        var latSpan = renderInput.Extent.MaxY - renderInput.Extent.MinY;
        var mercSpanY = mercatorExtent.YMax - mercatorExtent.YMin;
        if (latSpan <= 0 || mercSpanY <= 0 ||
            renderInput.Extent.MaxX <= renderInput.Extent.MinX || mercatorExtent.XMax <= mercatorExtent.XMin)
        {
            return null;
        }

        using var surface = SKSurface.Create(new SKImageInfo(renderInput.Width, renderInput.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        var span = ComputeGeographicHorizontalSpan(renderInput.Extent, mercatorExtent, renderInput.Width);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        for (var row = 0; row < renderInput.Height; row++)
        {
            DrawGeographicScanline(surface.Canvas, mercatorImage, (renderInput, mercatorExtent, span, row, sampling));
        }

        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static void DrawGeographicScanline(
        SKCanvas canvas,
        SKImage mercatorImage,
        (RasterMapRenderInput Input, CogMercatorExtent Mercator, (float SrcLeft, float SrcRight, float DstLeft, float DstRight) Span, int Row, SKSamplingOptions Sampling) state)
    {
        var height = state.Input.Height;
        var latSpan = state.Input.Extent.MaxY - state.Input.Extent.MinY;
        var topLat = state.Input.Extent.MaxY - (state.Row / (double)height * latSpan);
        var bottomLat = state.Input.Extent.MaxY - ((state.Row + 1) / (double)height * latSpan);
        if (bottomLat >= MaxMercatorLatitude || topLat <= -MaxMercatorLatitude)
        {
            return;
        }

        var (_, topMercY) = WebMercatorMath.LonLatToWebMercator(0d, Math.Clamp(topLat, -MaxMercatorLatitude, MaxMercatorLatitude));
        var (_, bottomMercY) = WebMercatorMath.LonLatToWebMercator(0d, Math.Clamp(bottomLat, -MaxMercatorLatitude, MaxMercatorLatitude));
        var mercSpanY = state.Mercator.YMax - state.Mercator.YMin;
        var srcTop = Math.Clamp((float)((state.Mercator.YMax - topMercY) / mercSpanY * height), 0f, height - 1e-3f);
        var srcBottom = Math.Clamp((float)((state.Mercator.YMax - bottomMercY) / mercSpanY * height), srcTop + 1e-3f, height);
        canvas.DrawImage(
            mercatorImage,
            new SKRect(state.Span.SrcLeft, srcTop, state.Span.SrcRight, srcBottom),
            new SKRect(state.Span.DstLeft, state.Row, state.Span.DstRight, state.Row + 1),
            state.Sampling);
    }

    private static (float SrcLeft, float SrcRight, float DstLeft, float DstRight) ComputeGeographicHorizontalSpan(
        SkiaMapRenderer.RenderExtent geographic,
        CogMercatorExtent mercatorExtent,
        int width)
    {
        var lonSpan = geographic.MaxX - geographic.MinX;
        var mercSpanX = mercatorExtent.XMax - mercatorExtent.XMin;
        var clampedMinLon = Math.Clamp(geographic.MinX, -180d, 180d);
        var clampedMaxLon = Math.Clamp(geographic.MaxX, -180d, 180d);
        var (clampedLeftMercX, _) = WebMercatorMath.LonLatToWebMercator(clampedMinLon, 0d);
        var (clampedRightMercX, _) = WebMercatorMath.LonLatToWebMercator(clampedMaxLon, 0d);
        return (
            (float)((clampedLeftMercX - mercatorExtent.XMin) / mercSpanX * width),
            (float)((clampedRightMercX - mercatorExtent.XMin) / mercSpanX * width),
            (float)((clampedMinLon - geographic.MinX) / lonSpan * width),
            (float)((clampedMaxLon - geographic.MinX) / lonSpan * width));
    }

    private static SKImage? DecodeCogTileImage(byte[] data, CogMetadata? metadata)
    {
        if (metadata is not null && CanDecodeRawCogSamples(metadata))
        {
            var rgba = CogTileEncoder.DecodeToRgba8888(data, metadata);
            return rgba is null
                ? null
                : SKImage.FromPixelCopy(new SKImageInfo(metadata.TileWidth, metadata.TileHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul), rgba);
        }

        return SKImage.FromEncodedData(data);
    }

    private static bool CanDecodeRawCogSamples(CogMetadata metadata)
        => metadata.Compression != "JPEG" && CogTileEncoder.CanEncodeDisplaySamples(metadata);

    private static bool IsCogServingEntitled(HttpContext context)
        => context.RequestServices.GetService<ILicenseEntitlementService>()?.CheckEntitlement(CogEntitlementKey).IsActive ?? true;

    private static IResult CreateCogEntitlementError(HttpContext context)
        => StandardErrorHelpers.CreatePaymentRequired(
            context,
            "COG Serving requires an active Pro entitlement. Install a license that includes 'raster.cloud-cog-serving'.",
            ["entitlement: " + CogEntitlementKey]);
}

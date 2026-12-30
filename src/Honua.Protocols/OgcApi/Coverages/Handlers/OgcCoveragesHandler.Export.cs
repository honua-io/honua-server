// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Coverages;
using Honua.Protocols.Ogc.Api.Coverages.Models;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.Ogc.Api.Coverages.Handlers;

internal sealed partial class OgcCoveragesHandler
{
    private sealed class CoverageScalingInput
    {
        public required string CollectionId { get; init; }
        public required RasterInfo Raster { get; init; }
        public required IReadOnlyDictionary<string, CrsDefinition> SupportedCrs { get; init; }
        public required int StorageSrid { get; init; }
        public required RasterQuery Query { get; init; }
        public OgcCoverageSpatialSubset.Bounds? SpatialSubset { get; init; }
    }

    private async Task<IResult> ServeZarrCoverageAsync(
        HttpContext context,
        (string CollectionId, ZarrRegistration Registration, string? Format, HonuaTelemetryScope Telemetry) target,
        CancellationToken cancellationToken)
    {
        var zarrResult = await _zarrCoverages.GetCoverageAsync(
                context,
                target.CollectionId,
                target.Registration,
                target.Format,
                cancellationToken)
            .ConfigureAwait(false);
        var statusCode = zarrResult is BackpressureHttpResult
            ? StatusCodes.Status503ServiceUnavailable
            : (zarrResult as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
        if (statusCode is >= 200 and < 300)
        {
            target.Telemetry.SetSuccess(1);
        }
        else
        {
            target.Telemetry.SetError();
        }

        return zarrResult;
    }

    private async Task<(RasterQuery Query, (int Width, int Height) RenderSize, IResult? Error)> ApplyCoverageScalingStepAsync(
        HttpContext context,
        CoverageScalingInput input,
        CancellationToken cancellationToken)
    {
        var scalingResult = await TryApplyScalingAsync(context, input, cancellationToken)
            .ConfigureAwait(false);
        if (!scalingResult.Success)
        {
            OgcCoveragesLog.ValidationFailed(_logger, input.CollectionId, scalingResult.Error);
            return (input.Query, default, StandardErrorHelpers.CreateBadRequest(context, scalingResult.Error));
        }

        return (scalingResult.Query, scalingResult.RenderSize, null);
    }

    internal static Task<(RasterAdmissionLeaseScope? Lease, IResult? Error)> TryAcquireCoverageRenderLeaseAsync(
        HttpContext context,
        (int Width, int Height) renderSize,
        CancellationToken cancellationToken)
        => TryAcquireCoverageRenderLeaseAsync(
            context,
            (renderSize.Width, renderSize.Height, 1, 1),
            cancellationToken);

    internal static Task<(RasterAdmissionLeaseScope? Lease, IResult? Error)> TryAcquireCoverageRenderLeaseAsync(
        HttpContext context,
        (int Width, int Height, int Bands, int BytesPerSample) renderSpec,
        CancellationToken cancellationToken)
    {
        var estimate = RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
        {
            Surface = RasterSurface.OgcCoverages,
            Operation = "get-coverage",
            Width = Math.Max(1, renderSpec.Width),
            Height = Math.Max(1, renderSpec.Height),
            Bands = Math.Max(1, renderSpec.Bands),
            BytesPerSample = Math.Max(1, renderSpec.BytesPerSample),
            IncludesDatabaseRead = true
        });
        return TryAcquireCoverageLeaseWithEstimateAsync(
            context,
            (estimate, (renderSpec.Width, renderSpec.Height), "ogc-coverages.export"),
            cancellationToken);
    }

    internal static Task<(RasterAdmissionLeaseScope? Lease, IResult? Error)> TryAcquireZarrCoverageLeaseAsync(
        HttpContext context,
        (ZarrCoverageSubsetPlan Plan, (int Width, int Height) RenderSize) target,
        CancellationToken cancellationToken)
    {
        var estimate = RasterWorkEstimators.ForZarrSubset(target.Plan, RasterSurface.OgcCoverages, "get-coverage");
        return TryAcquireCoverageLeaseWithEstimateAsync(
            context,
            (estimate, target.RenderSize, "ogc-coverages.zarr-export"),
            cancellationToken);
    }

    private static async Task<(RasterAdmissionLeaseScope? Lease, IResult? Error)> TryAcquireCoverageLeaseWithEstimateAsync(
        HttpContext context,
        (RasterWorkEstimate Estimate, (int Width, int Height) RenderSize, string HeavyOperation) work,
        CancellationToken cancellationToken)
    {
        var (admissionLease, admissionError) = RasterAdmissionHttpResults.TryAdmit(context, work.Estimate);
        if (admissionError is not null)
        {
            return (null, admissionError);
        }

        return await HeavyWorkAdmissionHttpResults
            .TryAcquireCombinedRenderLeaseAsync(
                context,
                (work.HeavyOperation, work.RenderSize.Width, work.RenderSize.Height),
                (admissionLease, cancellationToken))
            .ConfigureAwait(false);
    }

    private async ValueTask<((int Width, int Height) RenderSize, string? Error)> ValidateUnscaledCoverageSizeAsync(
        (RasterInfo Raster, int StorageSrid, RasterClipRegion? Clip) input,
        CancellationToken cancellationToken)
    {
        var (raster, storageSrid, clip) = input;
        if (clip is { } nativeClip)
        {
            var estimated = await TryEstimateNativeSubsetGridAsync((raster, storageSrid, nativeClip), cancellationToken)
                .ConfigureAwait(false);
            if ((raster.Width > MaxScaleSize || raster.Height > MaxScaleSize) &&
                (!estimated.HasValue || estimated.Value.Width > MaxScaleSize || estimated.Value.Height > MaxScaleSize))
            {
                return (default, $"Native subset must not exceed {MaxScaleSize.ToString(CultureInfo.InvariantCulture)} pixels on either axis. Select a smaller subset or use scale-size to bound the output.");
            }

            var renderSize = estimated.HasValue
                ? ClampRenderDimensions(estimated.Value)
                : (Math.Max(1, raster.Width), Math.Max(1, raster.Height));
            return (renderSize, null);
        }

        if (raster.Width > 0 &&
            raster.Height > 0 &&
            (raster.Width > MaxScaleSize || raster.Height > MaxScaleSize))
        {
            return (default, $"Coverage native size exceeds {MaxScaleSize.ToString(CultureInfo.InvariantCulture)} pixels on an axis. Use subset or bbox to select a smaller area, or resolution, scale-factor, or scale-size to downsample the output.");
        }

        return ((Math.Max(1, raster.Width), Math.Max(1, raster.Height)), null);
    }

    private async ValueTask<(double Width, double Height)?> TryEstimateNativeSubsetGridAsync(
        (RasterInfo Raster, int StorageSrid, RasterClipRegion Clip) input,
        CancellationToken cancellationToken)
    {
        var (raster, storageSrid, clip) = input;
        if (!HasAxisAlignedNativeGrid(raster, storageSrid))
        {
            return null;
        }

        var geometry = new WKBReader().Read(clip.Geometry);
        var clipSrid = clip.Srid ?? storageSrid;
        var totalWidth = 0.0;
        var maxHeight = 0.0;
        for (var i = 0; i < geometry.NumGeometries; i++)
        {
            var part = await EstimateGeometryGridPartAsync(
                (raster, storageSrid, clipSrid),
                geometry.GetGeometryN(i).EnvelopeInternal,
                cancellationToken).ConfigureAwait(false);
            if (!part.HasValue)
            {
                return null;
            }

            totalWidth += part.Value.Width;
            maxHeight = Math.Max(maxHeight, part.Value.Height);
        }

        return double.IsFinite(totalWidth) && double.IsFinite(maxHeight) ? (totalWidth, maxHeight) : null;
    }

    private static bool HasAxisAlignedNativeGrid(RasterInfo raster, int storageSrid)
        => raster.Extent is { } extent &&
           extent.Srid.GetValueOrDefault(storageSrid) == storageSrid &&
           raster.Width > 0 &&
           raster.Height > 0 &&
           IsFinitePositive(extent.XMax - extent.XMin) &&
           IsFinitePositive(extent.YMax - extent.YMin) &&
           // codeql[cs/equality-on-floats]: exact zero shear means an axis-aligned grid; a tolerance would serve a rotated grid as north-up
           (raster.GeoTransform is not { Length: >= 6 } transform || (transform[2] == 0 && transform[4] == 0));

    private async ValueTask<(double Width, double Height)?> EstimateGeometryGridPartAsync(
        (RasterInfo Raster, int StorageSrid, int ClipSrid) target,
        Envelope envelope,
        CancellationToken cancellationToken)
    {
        var extent = target.Raster.Extent!.Value;
        var bounds = target.ClipSrid == target.StorageSrid
            ? (MinX: envelope.MinX, MinY: envelope.MinY, MaxX: envelope.MaxX, MaxY: envelope.MaxY)
            : await _coordinateTransformService.TransformExtentAsync(
                envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY,
                target.ClipSrid, target.StorageSrid, cancellationToken).ConfigureAwait(false);
        if (!bounds.HasValue)
        {
            return null;
        }

        if (bounds.Value.MaxX <= extent.XMin || bounds.Value.MinX >= extent.XMax ||
            bounds.Value.MaxY <= extent.YMin || bounds.Value.MinY >= extent.YMax)
        {
            return (0.0, 0.0);
        }

        var nativeWidth = extent.XMax - extent.XMin;
        var nativeHeight = extent.YMax - extent.YMin;
        var width = Math.Ceiling((Math.Clamp(bounds.Value.MaxX, extent.XMin, extent.XMax) - extent.XMin) / nativeWidth * target.Raster.Width) -
                    Math.Floor((Math.Clamp(bounds.Value.MinX, extent.XMin, extent.XMax) - extent.XMin) / nativeWidth * target.Raster.Width);
        var height = Math.Ceiling((Math.Clamp(bounds.Value.MaxY, extent.YMin, extent.YMax) - extent.YMin) / nativeHeight * target.Raster.Height) -
                     Math.Floor((Math.Clamp(bounds.Value.MinY, extent.YMin, extent.YMax) - extent.YMin) / nativeHeight * target.Raster.Height);
        return double.IsFinite(width) && double.IsFinite(height) ? (width, height) : null;
    }

    private async ValueTask<(double Width, double Height)> ResolveDerivedOutputDimensionsAsync(
        (RasterInfo Raster, int StorageSrid, RasterQuery Query) target,
        (double ExtentWidth, double ExtentHeight, PixelSize PixelSize) scale,
        CancellationToken cancellationToken)
    {
        var width = Math.Max(1.0, Math.Ceiling(scale.ExtentWidth / scale.PixelSize.Width));
        var height = Math.Max(1.0, Math.Ceiling(scale.ExtentHeight / scale.PixelSize.Height));
        if (target.Query.ClipRegion is not { } clip || ResolveNativePixelSize(target.Raster) is not { } native)
        {
            return (width, height);
        }

        var nativeGrid = await TryEstimateNativeSubsetGridAsync((target.Raster, target.StorageSrid, clip), cancellationToken)
            .ConfigureAwait(false);
        var nativePixelsX = nativeGrid.HasValue
            ? Math.Max(1.0, nativeGrid.Value.Width)
            : Math.Max(1.0, Math.Ceiling(scale.ExtentWidth / native.Width));
        var nativePixelsY = nativeGrid.HasValue
            ? Math.Max(1.0, nativeGrid.Value.Height)
            : Math.Max(1.0, Math.Ceiling(scale.ExtentHeight / native.Height));
        var clippedWidth = Math.Ceiling(nativePixelsX * (native.Width / scale.PixelSize.Width));
        var clippedHeight = Math.Ceiling(nativePixelsY * (native.Height / scale.PixelSize.Height));
        return (Math.Max(width, clippedWidth), Math.Max(height, clippedHeight));
    }

    private static (int Width, int Height) ClampRenderDimensions((double Width, double Height) pixels)
        => ((int)Math.Clamp(pixels.Width, 1.0, MaxScaleSize), (int)Math.Clamp(pixels.Height, 1.0, MaxScaleSize));
}

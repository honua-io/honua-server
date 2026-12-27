// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using NtsEnvelope = NetTopologySuite.Geometries.Envelope;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed partial class Wcs20Handler
{
    private const long MaxWcsOutputPixels = 16L * 1024L * 1024L;

    private readonly record struct CoverageTrim(NtsEnvelope Envelope, CrsDefinition Crs);

    private readonly record struct CoverageGridSource(RasterInfo Raster, CoverageTrim? Trim);

    private readonly record struct CoverageGrid(int? ScaledWidth, int? ScaledHeight, (int Width, int Height) BaseGrid)
    {
        public bool CoversCoverage { get; init; }

        public int Width => ScaledWidth ?? BaseGrid.Width;

        public int Height => ScaledHeight ?? BaseGrid.Height;

        public RasterQuery ApplyScaling(RasterQuery query) =>
            query with { OutputWidth = ScaledWidth ?? query.OutputWidth, OutputHeight = ScaledHeight ?? query.OutputHeight };
    }

    private static async Task<(CoverageGrid Grid, WcsParameterError? Error)> ResolveCoverageGridAsync(
        HttpContext context,
        CoverageGridSource source,
        CancellationToken cancellationToken)
    {
        var (nativeTrim, missesCoverage) = await ResolveNativeTrimAsync(context, source, cancellationToken).ConfigureAwait(false);
        if (missesCoverage || (nativeTrim is not null && NativeTrimMissesCoverage(source.Raster, nativeTrim)))
        {
            return (default, CreateTrimMissesCoverageError(context.Request.Query));
        }

        var (grid, error) = ResolveCoverageGrid(context.Request.Query, source.Raster, nativeTrim);
        var coversCoverage = nativeTrim is not null
            && TryResolveExtent(source.Raster, out var extent)
            && nativeTrim.MinX <= extent.XMin && nativeTrim.MaxX >= extent.XMax
            && nativeTrim.MinY <= extent.YMin && nativeTrim.MaxY >= extent.YMax;
        return (grid with { CoversCoverage = coversCoverage }, error);
    }

    private static WcsParameterError CreateTrimMissesCoverageError(IQueryCollection query)
        => new(
            Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
            "The requested spatial subset does not intersect the coverage extent.",
            string.IsNullOrWhiteSpace(GetQueryValue(query, Wcs20Utilities.Parameters.BBox))
                ? Wcs20Utilities.Parameters.Subset
                : Wcs20Utilities.Parameters.BBox);

    // A trim in another CRS is projected to the coverage's native CRS so the trimmed pixel
    // count can be measured; when no projection is available the full grid stays the base.
    private static async Task<(NtsEnvelope? Trim, bool MissesCoverage)> ResolveNativeTrimAsync(
        HttpContext context,
        CoverageGridSource source,
        CancellationToken cancellationToken)
    {
        if (source.Trim is not { } requested)
        {
            return default;
        }

        var raster = source.Raster;
        if (IsNativeSubsettingCrs(raster, requested.Crs))
        {
            return (requested.Envelope, false);
        }

        var nativeSrid = raster.Extent?.Srid ?? raster.Srid;
        var transforms = context.RequestServices.GetService<ICoordinateTransformService>();
        if (nativeSrid is not > 0 || transforms is null)
        {
            return default;
        }

        var envelope = requested.Envelope;
        var projected = await transforms.TransformQueryExtentAsync(
                new((envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY), requested.Crs.Srid, nativeSrid.Value),
                cancellationToken)
            .ConfigureAwait(false);
        return projected.Box is { } bounds
            ? (new NtsEnvelope(bounds.MinX, bounds.MaxX, bounds.MinY, bounds.MaxY), false)
            : (null, projected.IsKnown);
    }

    // The base grid for the Scaling extension is the source grid after any SUBSET/BBOX trim.
    private static (CoverageGrid Grid, WcsParameterError? Error) ResolveCoverageGrid(
        IQueryCollection query,
        RasterInfo raster,
        NtsEnvelope? nativeTrim)
    {
        var baseGrid = ResolveBaseGrid(raster, nativeTrim);
        if (!TryResolveScaling(query, baseGrid.Width, baseGrid.Height, out var width, out var height, out var error))
        {
            return (default, error);
        }

        var grid = new CoverageGrid(width, height, baseGrid);

        // Validate the effective grid for every scaling operator and native export
        // before either the raster provider or a multidimensional reader allocates it.
        if (grid.Width > MaxWcsOutputDimension || grid.Height > MaxWcsOutputDimension)
        {
            return (grid, CreateCoverageAxisTooLargeError(query));
        }

        if ((long)grid.Width * grid.Height > MaxWcsOutputPixels)
        {
            return (grid, CreateCoveragePixelBudgetExceededError(query));
        }

        return (grid, null);
    }

    internal static WcsParameterError CreateCoverageAxisTooLargeError(IQueryCollection query)
        => new(
            Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
            $"Coverage output exceeds the {MaxWcsOutputDimension}-pixel per-axis limit. Select a smaller subset or down-scale the output.",
            ResolveOutputLimitLocator(query));

    internal static WcsParameterError CreateCoveragePixelBudgetExceededError(IQueryCollection query)
        => new(
            Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
            $"Coverage output exceeds the {MaxWcsOutputPixels}-pixel total limit. Select a smaller subset or down-scale the output.",
            ResolveOutputLimitLocator(query));

    private static string ResolveOutputLimitLocator(IQueryCollection query)
        => new[]
        {
            Wcs20Utilities.Parameters.ScaleSize,
            Wcs20Utilities.Parameters.ScaleFactor,
            Wcs20Utilities.Parameters.ScaleAxes,
            Wcs20Utilities.Parameters.ScaleExtent
        }.FirstOrDefault(parameter => !string.IsNullOrWhiteSpace(GetQueryValue(query, parameter)))
            ?? Wcs20Utilities.Parameters.CoverageId;
}

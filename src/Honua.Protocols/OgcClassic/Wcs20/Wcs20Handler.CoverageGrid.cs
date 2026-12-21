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
    private readonly record struct CoverageTrim(NtsEnvelope Envelope, CrsDefinition Crs);

    private readonly record struct CoverageGridSource(RasterInfo Raster, CoverageTrim? Trim);

    private readonly record struct CoverageGrid(int? ScaledWidth, int? ScaledHeight, (int Width, int Height) BaseGrid)
    {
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
        var nativeTrim = await ResolveNativeTrimAsync(context, source, cancellationToken).ConfigureAwait(false);
        return ResolveCoverageGrid(context.Request.Query, source.Raster, nativeTrim);
    }

    // A trim in another CRS is projected to the coverage's native CRS so the trimmed pixel
    // count can be measured; when no projection is available the full grid stays the base.
    private static async Task<NtsEnvelope?> ResolveNativeTrimAsync(
        HttpContext context,
        CoverageGridSource source,
        CancellationToken cancellationToken)
    {
        if (source.Trim is not { } requested)
        {
            return null;
        }

        var raster = source.Raster;
        if (IsNativeSubsettingCrs(raster, requested.Crs))
        {
            return requested.Envelope;
        }

        var nativeSrid = raster.Extent?.Srid ?? raster.Srid;
        var transforms = context.RequestServices.GetService<ICoordinateTransformService>();
        if (nativeSrid is not > 0 || transforms is null)
        {
            return null;
        }

        var envelope = requested.Envelope;
        var projected = await transforms.TransformExtentAsync(
                envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY,
                requested.Crs.Srid, nativeSrid.Value, cancellationToken)
            .ConfigureAwait(false);
        return projected is { } bounds ? new NtsEnvelope(bounds.MinX, bounds.MaxX, bounds.MinY, bounds.MaxY) : null;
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
        if (grid.Width > MaxWcsOutputDimension || grid.Height > MaxWcsOutputDimension ||
            (long)grid.Width * grid.Height > 16L * 1024L * 1024L)
        {
            return (grid, CreateCoverageOutputTooLargeError(query));
        }

        return (grid, null);
    }

    private static WcsParameterError CreateCoverageOutputTooLargeError(IQueryCollection query)
    {
        var locator = new[]
        {
            Wcs20Utilities.Parameters.ScaleSize,
            Wcs20Utilities.Parameters.ScaleFactor,
            Wcs20Utilities.Parameters.ScaleAxes,
            Wcs20Utilities.Parameters.ScaleExtent
        }.FirstOrDefault(parameter => !string.IsNullOrWhiteSpace(GetQueryValue(query, parameter)))
            ?? Wcs20Utilities.Parameters.CoverageId;
        return new WcsParameterError(
            Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
            $"Coverage output exceeds the {MaxWcsOutputDimension}-pixel per-axis limit. Select a smaller subset or down-scale the output.",
            locator);
    }
}

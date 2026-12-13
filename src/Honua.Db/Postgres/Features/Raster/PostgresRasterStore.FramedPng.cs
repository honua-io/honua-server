// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    private static bool CanFrameGrayPng(RasterQuery query, IReadOnlyList<StretchBounds>? bounds)
        => query.OutputFormat == RasterFormat.PNG
            && query.Bands is not { Length: > 0 }
            && query.RenderingClip is null
            && query.ResamplingAlgorithm is ResamplingAlgorithm.NearestNeighbor or ResamplingAlgorithm.Bilinear
            && bounds is [var range] && range.Lo < range.Hi;

    // ST_Clip assigns the pixel type's minimum as NoData when none is declared.
    // Reserve a separate sentinel before clipping so valid zeroes survive the warp.
    private static string PreserveValidZero(string pixels)
        => $"""
            (CASE WHEN ST_BandNoDataValue({pixels}, 1) IS NULL
                  THEN ST_SetBandNoDataValue(
                      ST_MapAlgebra({pixels}, 1, '64BF', '[rast]'::text, NULL::double precision), 1, 'NaN'::double precision)
                  ELSE {pixels} END)
            """;

    // Quantize once, after resampling. The source NoData mask still distinguishes
    // a valid minimum (opaque black) from missing data and out-of-bounds padding.
    private static string BuildFramedGrayPng(StretchBounds range)
    {
        var lo = FormatStretchNumber(range.Lo);
        var hi = FormatStretchNumber(range.Hi);
        // Reclass parses '-' as an interval delimiter even in exponents. Keep
        // fractional and extreme bounds on the clamping map algebra path.
        var useIntervals = range.Lo >= int.MinValue && range.Hi <= uint.MaxValue
            && double.IsInteger(range.Lo) && double.IsInteger(range.Hi);
        var gray = useIntervals
            ? $"ST_Reclass(n.rast, 1, '[{lo}-{hi}]:0-255,({hi}-4294967296]:255-255', '8BUI', 0)"
            : $"ST_MapAlgebra(n.rast, 1, '8BUI', '{BuildStretchMapAlgebraExpression(range.Lo, range.Hi)}', 0)";
        const string alpha = "ST_MapAlgebra(n.rast, 1, '8BUI', '255', 0)";
        return $"""
            (SELECT ST_AddBand(
                ST_SetBandNoDataValue({gray}, 1, NULL::double precision),
                ST_SetBandNoDataValue({alpha}, 1, NULL::double precision), 1)
             FROM (SELECT transformed.rast OFFSET 0) AS n)
            """;
    }
}

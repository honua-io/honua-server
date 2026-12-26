// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    private static bool CanFrameGrayPng(RasterQuery query, RasterStatistics[] stats, StretchBounds range)
        => query.OutputFormat == RasterFormat.PNG
            && query.Bands is not { Length: > 0 }
            && query.RenderingClip is null
            && query.ResamplingAlgorithm is ResamplingAlgorithm.NearestNeighbor or ResamplingAlgorithm.Bilinear
            && stats is [{ Band: 1 }] && range.Lo < range.Hi;

    // ST_Clip assigns the pixel type's minimum as NoData when none is declared.
    // Reserve a separate sentinel before clipping so valid zeroes survive the warp.
    private static string PrepareGraySource(string pixels, StretchBounds range, ResamplingAlgorithm algorithm)
    {
        // The warp retains the source pixel type. When the stretch expands each integer
        // step into multiple grays, retain fractional samples until the final stretch.
        // Map algebra reparses its NoData argument as SQL, so use a finite value
        // outside every integer pixel type for masked samples.
        const string integerNoData = "-4294967296::double precision";
        var widen = algorithm == ResamplingAlgorithm.Bilinear && range.Hi - range.Lo < byte.MaxValue
            ? $"""
                WHEN ST_BandPixelType({pixels}, 1) NOT IN ('32BF', '64BF')
                THEN ST_SetBandNoDataValue(
                    ST_MapAlgebra({pixels}, 1, '64BF', '[rast]'::text, {integerNoData}), 1, {integerNoData})
                """
            : string.Empty;
        return $"""
            (CASE WHEN ST_BandNoDataValue({pixels}, 1) IS NULL
                  THEN ST_SetBandNoDataValue(
                      ST_MapAlgebra({pixels}, 1, '64BF', '[rast]'::text, NULL::double precision), 1, 'NaN'::double precision)
                  {widen}
                  ELSE {pixels} END)
            """;
    }

    private readonly record struct DisplayExportPlan(
        bool IsUnrenderedPicture,
        RasterStatistics[] DisplayStats,
        bool FramedGray,
        StretchBounds GrayRange,
        string SourceRasterExpression);

    private async Task<DisplayExportPlan> PrepareDisplayExportAsync(
        System.Data.Common.DbConnection connection,
        RasterQuery query,
        (int LayerId, long[] RasterIds, bool FrameClipExtent, string SourcePixels) target,
        CancellationToken cancellationToken)
    {
        var isUnrenderedPicture = IsUnrenderedPicture(query);
        var displayStats = isUnrenderedPicture
            ? await ReadDisplayStatisticsAsync(
                new SourceRangeRequest
                {
                    Connection = connection,
                    LayerId = target.LayerId,
                    RasterIds = target.RasterIds,
                    Bands = query.Bands
                },
                cancellationToken).ConfigureAwait(false)
            : [];
        var displayBounds = DefaultDisplayStretch.Resolve(displayStats);
        var grayRange = displayBounds?[0] ?? StretchBounds.Byte;
        var framedGray = target.FrameClipExtent && CanFrameGrayPng(query, displayStats, grayRange);
        var sourceExpr = framedGray
            ? PrepareGraySource(target.SourcePixels, grayRange, query.ResamplingAlgorithm)
            : target.SourcePixels;
        return new DisplayExportPlan(isUnrenderedPicture, displayStats, framedGray, grayRange, sourceExpr);
    }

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

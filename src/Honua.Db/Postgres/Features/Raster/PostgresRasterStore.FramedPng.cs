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

    private readonly record struct DisplayExportPlan
    {
        public required bool IsUnrenderedPicture { get; init; }

        public required RasterStatistics[] DisplayStats { get; init; }

        public required bool FramedGray { get; init; }

        public required StretchBounds GrayRange { get; init; }

        public required string SourceRasterExpression { get; init; }
    }

    private readonly record struct DisplayExportRequest
    {
        public required System.Data.Common.DbConnection Connection { get; init; }

        public required RasterQuery Query { get; init; }

        public required int LayerId { get; init; }

        public required long[] RasterIds { get; init; }

        public required bool FrameClipExtent { get; init; }

        public required string SourcePixels { get; init; }
    }

    private static DisplayExportRequest BuildMosaicDisplayRequest(
        (System.Data.Common.DbConnection Connection, RasterQuery Query) context,
        (int LayerId, long[] RasterIds, bool FrameClipExtent) target)
        => new()
        {
            Connection = context.Connection,
            Query = context.Query,
            LayerId = target.LayerId,
            RasterIds = target.RasterIds,
            FrameClipExtent = target.FrameClipExtent,
            SourcePixels = MosaicSourcePixels
        };

    private async Task<DisplayExportPlan> PrepareDisplayExportAsync(
        DisplayExportRequest request,
        CancellationToken cancellationToken)
    {
        var isUnrenderedPicture = IsUnrenderedPicture(request.Query);
        var displayStats = isUnrenderedPicture
            ? await ReadDisplayStatisticsAsync(
                new SourceRangeRequest
                {
                    Connection = request.Connection,
                    LayerId = request.LayerId,
                    RasterIds = request.RasterIds,
                    Bands = request.Query.Bands
                },
                cancellationToken).ConfigureAwait(false)
            : [];
        var displayBounds = DefaultDisplayStretch.Resolve(displayStats);
        var grayRange = displayBounds?[0] ?? StretchBounds.Byte;
        var framedGray = request.FrameClipExtent && CanFrameGrayPng(request.Query, displayStats, grayRange);
        var sourceExpr = framedGray
            ? PrepareGraySource(request.SourcePixels, grayRange, request.Query.ResamplingAlgorithm)
            : request.SourcePixels;
        return new DisplayExportPlan
        {
            IsUnrenderedPicture = isUnrenderedPicture,
            DisplayStats = displayStats,
            FramedGray = framedGray,
            GrayRange = grayRange,
            SourceRasterExpression = sourceExpr
        };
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

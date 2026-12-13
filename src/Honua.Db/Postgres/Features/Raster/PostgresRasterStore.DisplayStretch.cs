// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    // Statistics are read on the export's own connection, so an export never holds one pooled
    // connection while it waits for another.
    private sealed record SourceRangeRequest
    {
        public required DbConnection Connection { get; init; }

        public required int LayerId { get; init; }

        public required long[] RasterIds { get; init; }

        public int[]? Bands { get; init; }
    }

    // PNG and JPEG carry 8-bit samples, so a picture of a deeper raster with no rendering rule gets
    // the same automatic stretch as a tile. TIFF, COG and raw output keep the source values.
    private async Task<string> ApplyDefaultDisplayStretchAsync(
        string rasterExpr,
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        var bounds = await ReadDisplayBoundsAsync(source, cancellationToken).ConfigureAwait(false);
        return bounds is { Count: > 0 } ? BuildStretchedRasterExpression(rasterExpr, bounds) : rasterExpr;
    }

    private async Task<IReadOnlyList<StretchBounds>?> ReadDisplayBoundsAsync(
        SourceRangeRequest source, CancellationToken cancellationToken)
    {
        var stats = await ReadSourceRangeAsync(source, cancellationToken).ConfigureAwait(false);
        if (source.Bands is null && stats.Length > 4)
        {
            stats = stats[..3];
        }

        return BuildAutoTileStretchBounds(stats);
    }

    private static bool IsUnrenderedPicture(RasterQuery query)
        => query.OutputFormat is RasterFormat.PNG or RasterFormat.JPEG
            && query.Stretch is null
            && query.Colormap is null
            && query.BandArithmetic is null
            && query.Terrain is null;

    private static bool RequiresDisplayBandCap(RasterFormat format)
        => format is RasterFormat.PNG or RasterFormat.JPEG;

    private static bool ShouldCapDisplayBands(RasterQuery query)
        => query.Bands is not { Length: > 0 }
            && RequiresDisplayBandCap(query.OutputFormat)
            && query.BandArithmetic is null
            && query.Terrain is null
            && query.Colormap is null;

    internal static string BuildDisplayBandCapExpression(string rasterExpression)
        => $"(WITH band_cap_input AS MATERIALIZED (SELECT {rasterExpression} AS rast) "
            + "SELECT CASE WHEN ST_NumBands(rast) > 4 THEN ST_Band(rast, ARRAY[1,2,3]) ELSE rast END FROM band_cap_input)";

    private static IReadOnlyList<StretchBounds>? CapDisplayStretchBounds(
        IReadOnlyList<StretchBounds>? stretchBounds, RasterFormat format)
        => RequiresDisplayBandCap(format) && stretchBounds is { Count: > 4 }
            ? [stretchBounds[0], stretchBounds[1], stretchBounds[2]]
            : stretchBounds;

    private async Task<RasterStatistics[]> ReadSourceRangeAsync(SourceRangeRequest source, CancellationToken cancellationToken)
    {
        var stats = source.RasterIds.Length == 1
            ? await ReadOrBackfillRasterStatisticsAsync(source, cancellationToken).ConfigureAwait(false)
            : await ReadMosaicSourceRangeAsync(source, cancellationToken).ConfigureAwait(false);
        return source.Bands is null ? [.. stats] : OrderStatisticsByRequestedBands(stats, source.Bands);
    }

    // Statistics are persisted at import; a raster registered before that is computed once and persisted.
    private async Task<List<RasterStatistics>> ReadOrBackfillRasterStatisticsAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        var rasterId = source.RasterIds[0];
        var stats = await ReadPersistedRasterStatisticsAsync(source.Connection, transaction: null, rasterId, cancellationToken)
            .ConfigureAwait(false);
        return stats.Count > 0
            ? stats
            : await BackfillRasterStatisticsAsync(source.Connection, source.LayerId, rasterId, cancellationToken).ConfigureAwait(false);
    }

    // The union of the sources' persisted ranges bounds whatever a merge produces, whichever source
    // wins an overlap, without scanning the merged pixels.
    private async Task<List<RasterStatistics>> ReadMosaicSourceRangeAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        await using var command = source.Connection.CreateCommand();
        command.CommandText = $"""
            SELECT band_number, MIN(min_value), MAX(max_value), NULL::double precision, NULL::double precision,
                   NULL::bigint, NULL::bigint
            FROM {_rasterStatisticsTable}
            WHERE raster_data_id = ANY(@rasterIds)
            GROUP BY band_number
            ORDER BY band_number
            """;
        AddParameter(command, "@rasterIds", source.RasterIds);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadStatisticsRowsAsync(reader, cancellationToken).ConfigureAwait(false);
    }
}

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
        var stats = await ReadDisplayStatisticsAsync(source, cancellationToken).ConfigureAwait(false);
        var bounds = BuildAutoTileStretchBounds(stats);
        return bounds is { Count: > 0 } ? BuildStretchedRasterExpression(rasterExpr, bounds) : rasterExpr;
    }

    private async Task<RasterStatistics[]> ReadDisplayStatisticsAsync(
        SourceRangeRequest source, CancellationToken cancellationToken)
    {
        var stats = await ReadSourceRangeAsync(source, cancellationToken).ConfigureAwait(false);
        return source.Bands is not { Length: > 0 } && stats.Length > 4 ? stats[..3] : stats;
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
        return source.Bands is { Length: > 0 } bands ? OrderStatisticsByRequestedBands(stats, bands) : [.. stats];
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

    // The union of the sources' own ranges bounds whatever a merge produces, whichever source
    // wins an overlap, without scanning the merged pixels.
    private async Task<List<RasterStatistics>> ReadMosaicSourceRangeAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        var backfilled = new List<RasterStatistics>();
        foreach (var rasterId in await ReadRasterIdsWithoutStatisticsAsync(source, cancellationToken).ConfigureAwait(false))
        {
            backfilled.AddRange(await BackfillRasterStatisticsAsync(
                source.Connection, source.LayerId, rasterId, cancellationToken).ConfigureAwait(false));
        }

        var persisted = await ReadPersistedSourceRangeAsync(source, cancellationToken).ConfigureAwait(false);
        return backfilled.Count == 0 ? persisted : UnionRangesByBand(persisted.Concat(backfilled));
    }

    private static List<RasterStatistics> UnionRangesByBand(IEnumerable<RasterStatistics> ranges)
        => [.. ranges
            .GroupBy(static range => range.Band)
            .OrderBy(static band => band.Key)
            .Select(static band => new RasterStatistics
            {
                Band = band.Key,
                MinValue = band.Min(static range => range.MinValue),
                MaxValue = band.Max(static range => range.MaxValue)
            })];

    private async Task<List<long>> ReadRasterIdsWithoutStatisticsAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        await using var command = source.Connection.CreateCommand();
        command.CommandText = $"""
            SELECT rd.id
            FROM {_rasterDataTable} rd
            WHERE rd.layer_id = @layerId
              AND rd.id = ANY(@rasterIds)
              AND NOT EXISTS (SELECT 1 FROM {_rasterStatisticsTable} rs WHERE rs.raster_data_id = rd.id)
            ORDER BY rd.id
            """;
        AddParameter(command, "@layerId", source.LayerId);
        AddParameter(command, "@rasterIds", source.RasterIds);

        var rasterIds = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rasterIds.Add(reader.GetInt64(0));
        }

        return rasterIds;
    }

    private async Task<List<RasterStatistics>> ReadPersistedSourceRangeAsync(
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

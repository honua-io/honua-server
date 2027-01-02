// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;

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

    private readonly record struct DefaultDisplayStretchRequest
    {
        public required string RasterExpression { get; init; }

        public required SourceRangeRequest Source { get; init; }

        public required RasterFormat Format { get; init; }
    }

    // PNG and JPEG carry 8-bit samples, so a picture of a deeper raster with no rendering rule gets
    // the same automatic stretch as a tile. TIFF, COG and raw output keep the source values.
    private async Task<string> ApplyDefaultDisplayStretchAsync(
        DefaultDisplayStretchRequest request,
        CancellationToken cancellationToken)
    {
        var stats = await ReadDisplayStatisticsAsync(request.Source, cancellationToken).ConfigureAwait(false);
        return BuildDefaultDisplayExpression(
            request.RasterExpression,
            stats,
            new StretchedDisplayOptions { Format = request.Format, SelectedBands = request.Source.Bands });
    }

    private static string BuildDefaultDisplayExpression(
        string rasterExpression, RasterStatistics[] stats, StretchedDisplayOptions options)
    {
        if (stats.Length == 0)
        {
            return rasterExpression;
        }

        var drawnBands = options.SelectedBands is { Length: > 0 } ? stats.Length : PictureBandCount(stats.Length);
        return DefaultDisplayStretch.Resolve(stats) is { } bounds
            ? BuildStretchedDisplayExpression(rasterExpression, [.. bounds.Take(drawnBands)], options)
            : BuildByteDisplayExpression(rasterExpression, drawnBands, options.Format);
    }

    private const string MergedSourceNoDataBandsColumn = "source_nodata_bands";

    internal const string SourceNoDataBandsSql =
        "ARRAY[COALESCE(bool_or(ST_BandNoDataValue(rast, 1) IS NOT NULL), FALSE), "
        + "COALESCE(bool_or(ST_NumBands(rast) >= 2 AND ST_BandNoDataValue(rast, 2) IS NOT NULL), FALSE), "
        + "COALESCE(bool_or(ST_NumBands(rast) >= 3 AND ST_BandNoDataValue(rast, 3) IS NOT NULL), FALSE)]";

    internal readonly record struct StretchedDisplayOptions
    {
        public required RasterFormat Format { get; init; }

        // ST_Union gives every merged band a NoData value, so a mosaic names the boolean array column
        // that records which bands its sources declared.
        public string? SourceNoDataBands { get; init; }

        // A frame larger than the raster holds NoData in every band outside it, even in bands whose sources declared none.
        public bool HasFramePadding { get; init; }

        public int[]? SelectedBands { get; init; }
    }

    // A 16-bit PNG scales samples to 65535, so samples already inside the 8-bit range would be nearly
    // black. Signed and float rasters with NoData inside the 8-bit range lose their mask when GDAL
    // clamps negative NoData to 0, so PNG emits an explicit validity alpha band for them.
    internal static string BuildByteDisplayExpression(
        string rasterExpression, int colorBands, RasterFormat format = RasterFormat.PNG)
    {
        var bands = string.Join(", ", Enumerable.Range(1, colorBands).Select(BuildByteBandExpression));
        var bytes = $"ST_AddBand(NULL::raster, ARRAY[{bands}]::raster[])";
        var alphaBand = (colorBands + 1).ToString(CultureInfo.InvariantCulture);
        var withAlpha = colorBands is 1 or DefaultDisplayStretch.ColorBands
            ? $"CASE WHEN ST_NumBands(u.rast) = {alphaBand} THEN ST_AddBand({bytes}, {BuildByteAlphaExpression("u.rast", colorBands + 1)}) ELSE {bytes} END"
            : bytes;
        return $"(WITH u AS MATERIALIZED (SELECT {rasterExpression} AS rast) "
            + $"SELECT CASE WHEN ST_BandPixelType(u.rast, 1) = '16BUI' THEN {withAlpha} {BuildSignedNoDataBranch(colorBands, format)}ELSE u.rast END FROM u)";
    }

    internal static string BuildSignedNoDataDisplayExpression(string rasterExpression, int colorBands)
        => $"(WITH u AS MATERIALIZED (SELECT {rasterExpression} AS rast) "
            + $"SELECT CASE {BuildSignedNoDataBranch(colorBands, RasterFormat.PNG)}ELSE u.rast END FROM u)";

    private static string BuildSignedNoDataBranch(int colorBands, RasterFormat format)
    {
        if (format != RasterFormat.PNG)
        {
            return string.Empty;
        }

        var maskedColorBands = colorBands == 2 ? 1 : colorBands;
        return "WHEN ST_BandPixelType(u.rast, 1) IN ('8BSI', '16BSI', '32BSI', '32BF', '64BF') "
            + $"AND ({BuildAnyBandHasNoDataSql("u.rast", maskedColorBands)}) THEN {BuildMaskedByteDisplayExpression("u.rast", maskedColorBands)} ";
    }

    private static string BuildAnyBandHasNoDataSql(string raster, int colorBands)
        => string.Join(" OR ", Enumerable.Range(1, colorBands).Select(band =>
        {
            var bandText = band.ToString(CultureInfo.InvariantCulture);
            return band == 1
                ? $"ST_BandNoDataValue({raster}, 1) IS NOT NULL"
                : $"(ST_NumBands({raster}) >= {bandText} AND ST_BandNoDataValue({raster}, {bandText}) IS NOT NULL)";
        }));

    private static string BuildMaskedByteDisplayExpression(string raster, int colorBands)
    {
        var bands = string.Join(", ", Enumerable.Range(1, colorBands).Select(band =>
        {
            var bandText = band.ToString(CultureInfo.InvariantCulture);
            return $"ST_SetBandNoDataValue(ST_MapAlgebra({raster}, {bandText}, '8BUI', 'LEAST(255.0, GREATEST(0.0, [rast.val]))', 0), 1, NULL::double precision)";
        }));
        var alpha = BuildValidMaskAlphaBand(raster, colorBands);
        return $"ST_AddBand(NULL::raster, ARRAY[{bands}, {alpha}]::raster[])";
    }

    private static string BuildValidMaskAlphaBand(string raster, int colorBands)
    {
        var mask = BuildSingleBandValidMask(raster, 1);
        for (var band = 2; band <= colorBands; band++)
        {
            mask = CombineMasks("LEAST", mask, BuildSingleBandValidMask(raster, band));
        }

        return mask;
    }

    private static string BuildAnyBandValidMask(string raster)
        => Enumerable.Range(1, DefaultDisplayStretch.ColorBands)
            .Select(band => BuildSingleBandValidMask(raster, band))
            .Aggregate(static (left, right) => CombineMasks("GREATEST", left, right));

    private static string CombineMasks(string function, string left, string right)
        => $"ST_SetBandNoDataValue(ST_MapAlgebra({left}, 1, {right}, 1, '{function}([rast1.val], [rast2.val])', '8BUI'), 1, NULL::double precision)";

    private static string BuildSingleBandValidMask(string raster, int band)
    {
        var bandText = band.ToString(CultureInfo.InvariantCulture);
        return $"ST_SetBandNoDataValue(ST_MapAlgebra({raster}, {bandText}, '8BUI', '255', 0), 1, NULL::double precision)";
    }

    private static string ClearBandNoData(string raster, int bandCount)
    {
        var current = raster;
        for (var band = 1; band <= bandCount; band++)
        {
            var bandText = band.ToString(CultureInfo.InvariantCulture);
            current = $"ST_SetBandNoDataValue({current}, {bandText}, NULL::double precision)";
        }

        return current;
    }

    private static string ClearUndeclaredNoData(string raster, string declaredBands)
        => Enumerable.Range(1, DefaultDisplayStretch.ColorBands).Aggregate(raster, (current, band) =>
        {
            var bandText = band.ToString(CultureInfo.InvariantCulture);
            return $"ST_SetBandNoDataValue({current}, {bandText}, CASE WHEN {declaredBands}[{bandText}] THEN ST_BandNoDataValue({raster}, {bandText}) END)";
        });

    // A NoData value that does not fit a byte moves to 0, and valid black moves to 1 to stay opaque.
    private static string BuildByteBandExpression(int band)
    {
        var bandText = band.ToString(CultureInfo.InvariantCulture);
        var noData = $"ST_BandNoDataValue(u.rast, {bandText})";
        return $"CASE WHEN {noData} > 255 "
            + $"THEN ST_SetBandNoDataValue(ST_MapAlgebra(u.rast, {bandText}, '8BUI', 'GREATEST(1.0, LEAST(255.0, [rast.val]))', 0), 1, 0) "
            + $"ELSE ST_SetBandNoDataValue(ST_MapAlgebra(u.rast, {bandText}, '8BUI', '[rast.val]', {noData}), 1, {noData}) END";
    }

    public async Task<RasterStatistics[]> GetDefaultDisplayStatisticsAsync(
        int layerId,
        long[] rasterIds,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return [];
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadDisplayStatisticsAsync(
            new SourceRangeRequest { Connection = connection, LayerId = layerId, RasterIds = rasterIds },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterStatistics[]> ReadDisplayStatisticsAsync(
        SourceRangeRequest source, CancellationToken cancellationToken)
    {
        var stats = await ReadSourceRangeAsync(source, cancellationToken).ConfigureAwait(false);
        return source.Bands is not { Length: > 0 } && stats.Length > DefaultDisplayStretch.ColorBands ? stats[..DefaultDisplayStretch.ColorBands] : stats;
    }

    private static bool IsUnrenderedPicture(RasterQuery query)
        => query.OutputFormat is RasterFormat.PNG or RasterFormat.JPEG
            && query.Stretch is null
            && query.Colormap is null
            && query.BandArithmetic is null
            && query.Terrain is null;

    // A GeoTIFF or COG tile carries data, so floating-point samples inside the 8-bit range keep their values.
    private static IReadOnlyList<StretchBounds>? ResolveTileStretch(IReadOnlyList<RasterStatistics> stats, RasterFormat format)
        => RequiresDisplayBandCap(format) || DefaultDisplayStretch.ExceedsByteRange(stats)
            ? DefaultDisplayStretch.Resolve(stats)
            : null;

    private static bool RequiresDisplayBandCap(RasterFormat format)
        => format is RasterFormat.PNG or RasterFormat.JPEG;

    private static bool ShouldCapDisplayBands(RasterQuery query)
        => query.Bands is not { Length: > 0 }
            && RequiresDisplayBandCap(query.OutputFormat)
            && query.BandArithmetic is null
            && query.Terrain is null
            && query.Colormap is null;

    internal static string BuildDisplayBandCapExpression(string rasterExpression, RecordedAlphaSql alpha)
        => $"(WITH band_cap_input AS MATERIALIZED (SELECT {rasterExpression} AS rast) "
            + $"SELECT {SelectDisplayBands("rast", alpha)} FROM band_cap_input)";

    // A picture draws band one as gray or bands one to three as colour. The band after them is kept
    // only when it is recorded as alpha; otherwise it is data such as near infrared, and reading it
    // as opacity hides valid pixels.
    internal static string SelectDisplayBands(string raster, RecordedAlphaSql alpha)
        => $"CASE WHEN ST_NumBands({raster}) > 4 OR (ST_NumBands({raster}) = 4 AND NOT ({alpha.FourthBand})) "
            + $"THEN ST_Band({raster}, ARRAY[1,2,3]) "
            + $"WHEN ST_NumBands({raster}) = 2 AND NOT ({alpha.SecondBand}) THEN ST_Band({raster}, 1) "
            + $"ELSE {raster} END";

    // JPEG has no alpha channel, so it never carries one.
    private RecordedAlphaSql AlphaSql(RasterFormat format, string rasterPredicate)
        => format == RasterFormat.PNG ? RecordedAlphaSql.For(_rasterDataTable, rasterPredicate) : RecordedAlphaSql.None;

    private static int PictureBandCount(int bandCount)
        => bandCount == 2 ? 1 : Math.Min(bandCount, DefaultDisplayStretch.ColorBands);

    // One bound over two bands, or three over four, means the display selection kept a recorded alpha band. Opacity
    // is an absolute scale, so it is converted to bytes instead of stretched over its observed range.
    // On PNG, stretched bands clear their inherited 0 NoData and carry an explicit validity alpha
    // band when a color band defines NoData, so a valid minimum (mapped to 0) stays opaque black
    // while missing samples stay transparent and NoData-free RGB stays 3-band opaque.
    internal static string BuildStretchedDisplayExpression(
        string rasterExpression,
        IReadOnlyList<StretchBounds> bounds,
        RasterFormat format = RasterFormat.TIFF)
        => BuildStretchedDisplayExpression(rasterExpression, bounds, new StretchedDisplayOptions { Format = format });

    internal static string BuildStretchedDisplayExpression(
        string rasterExpression,
        IReadOnlyList<StretchBounds> bounds,
        StretchedDisplayOptions options)
    {
        if (options.Format != RasterFormat.PNG)
        {
            return bounds.Count != DefaultDisplayStretch.ColorBands
                ? BuildStretchedRasterExpression(rasterExpression, bounds)
                : $"(WITH display_source AS MATERIALIZED (SELECT {rasterExpression} AS rast), "
                    + $"display_colors AS MATERIALIZED (SELECT rast, {BuildStretchedRasterExpression("display_source.rast", bounds)} AS colors FROM display_source) "
                    + $"SELECT CASE WHEN ST_NumBands(rast) = 4 THEN ST_AddBand(colors, {BuildByteAlphaExpression("rast", 4)}) ELSE colors END FROM display_colors)";
        }

        if (bounds.Count == 1)
        {
            return BuildSingleBandStretchedPngExpression(rasterExpression, bounds);
        }

        if (bounds.Count == DefaultDisplayStretch.ColorBands)
        {
            return BuildColorBandsStretchedPngExpression(rasterExpression, bounds, options);
        }

        return BuildStretchedRasterExpression(rasterExpression, bounds);
    }

    private static string BuildSingleBandStretchedPngExpression(
        string rasterExpression,
        IReadOnlyList<StretchBounds> bounds)
    {
        var gray = BuildStretchedRasterExpression("display_source.rast", bounds);
        var opaqueGray = ClearBandNoData(gray, 1);
        var masked = $"ST_AddBand({opaqueGray}, {BuildValidMaskAlphaBand("display_source.rast", 1)}, 1)";
        var withRecordedAlpha = $"ST_AddBand({opaqueGray}, {ClearBandNoData(BuildByteAlphaExpression("display_source.rast", 2), 1)}, 1)";
        return $"(WITH display_source AS MATERIALIZED (SELECT {rasterExpression} AS rast) "
            + $"SELECT CASE WHEN ST_NumBands(display_source.rast) = 1 THEN {masked} "
            + $"WHEN ST_NumBands(display_source.rast) = 2 THEN {withRecordedAlpha} ELSE {gray} END FROM display_source)";
    }

    private static string BuildColorBandsStretchedPngExpression(
        string rasterExpression,
        IReadOnlyList<StretchBounds> bounds,
        StretchedDisplayOptions options)
    {
        var colors = ClearBandNoData("colors", DefaultDisplayStretch.ColorBands);
        var recordedAlpha = $"ST_SetBandNoDataValue({BuildByteAlphaExpression("rast", 4)}, 1, NULL::double precision)";
        var maskSource = options.SourceNoDataBands is { } declared ? ClearUndeclaredNoData("rast", declared) : "rast";
        var validityAlpha = BuildValidMaskAlphaBand(maskSource, DefaultDisplayStretch.ColorBands);
        if (options.HasFramePadding)
        {
            validityAlpha = CombineMasks("LEAST", validityAlpha, BuildAnyBandValidMask("rast"));
        }

        var hasNoData = options is { SourceNoDataBands: { } declaredBands, HasFramePadding: false }
            ? $"TRUE = ANY({declaredBands})"
            : "ST_BandNoDataValue(rast, 1) IS NOT NULL "
                + "OR ST_BandNoDataValue(rast, 2) IS NOT NULL "
                + "OR ST_BandNoDataValue(rast, 3) IS NOT NULL";
        return $"(WITH display_source AS MATERIALIZED (SELECT {rasterExpression} AS rast), "
            + $"display_colors AS MATERIALIZED (SELECT rast, {BuildStretchedRasterExpression("display_source.rast", bounds)} AS colors FROM display_source) "
            + $"SELECT CASE WHEN ST_NumBands(rast) = 4 THEN ST_AddBand({colors}, {recordedAlpha}) "
            + $"WHEN {hasNoData} THEN ST_AddBand({colors}, {validityAlpha}) "
            + $"ELSE {colors} END FROM display_colors)";
    }

    private static string BuildByteAlphaExpression(string raster, int band)
    {
        var bandText = band.ToString(CultureInfo.InvariantCulture);
        return $"ST_MapAlgebra({raster}, {bandText}, '8BUI', CASE WHEN ST_BandPixelType({raster}, {bandText}) = '16BUI' "
            + "THEN 'LEAST(255.0, GREATEST(0.0, [rast.val] / 257.0))' ELSE '[rast.val]' END, 0)";
    }

    internal static IReadOnlyList<StretchBounds>? CapDisplayStretchBounds(
        IReadOnlyList<StretchBounds>? stretchBounds, RasterFormat format)
        => RequiresDisplayBandCap(format) && stretchBounds is not null
            ? [.. stretchBounds.Take(PictureBandCount(stretchBounds.Count))]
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
        var stats = await ReadPersistedRasterStatisticsAsync(
                new RasterStatisticsLookup
                {
                    Connection = source.Connection,
                    LayerId = source.LayerId,
                    RasterId = rasterId
                },
                cancellationToken)
            .ConfigureAwait(false);
        return stats.Count > 0
            ? stats
            : await BackfillRasterStatisticsAsync(source.Connection, source.LayerId, rasterId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<RasterStatistics>> ReadLayerSourceRangeAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        var backfilled = await BackfillMissingStatisticsAsync(source, cancellationToken).ConfigureAwait(false);
        var persisted = await ReadPersistedLayerRangeAsync(source, cancellationToken).ConfigureAwait(false);
        return backfilled.Count == 0 ? persisted : UnionRangesByBand(persisted.Concat(backfilled));
    }

    private async Task<List<RasterStatistics>> BackfillMissingStatisticsAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        var backfilled = new List<RasterStatistics>();
        foreach (var rasterId in await ReadRasterIdsWithoutStatisticsAsync(source, cancellationToken).ConfigureAwait(false))
        {
            backfilled.AddRange(await BackfillRasterStatisticsAsync(
                source.Connection, source.LayerId, rasterId, cancellationToken).ConfigureAwait(false));
        }

        return backfilled;
    }

    // The union of the sources' own ranges bounds whatever a merge produces, whichever source
    // wins an overlap, without scanning the merged pixels.
    private async Task<List<RasterStatistics>> ReadMosaicSourceRangeAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        var backfilled = await BackfillMissingStatisticsAsync(source, cancellationToken).ConfigureAwait(false);
        var persisted = await ReadPersistedSourceRangeAsync(source, cancellationToken).ConfigureAwait(false);
        return backfilled.Count == 0 ? persisted : UnionRangesByBand(persisted.Concat(backfilled));
    }

    internal const string AggregatePixelTypeSql =
        "COALESCE(MAX(CASE WHEN UPPER(rd.pixel_type) IN ('32BF', '64BF') THEN rd.pixel_type END), MAX(rd.pixel_type))";

    private string ReadPersistedLayerRangeSql() => $"""
        SELECT rs.band_number, MIN(rs.min_value), MAX(rs.max_value), NULL::double precision, NULL::double precision,
               NULL::bigint, NULL::bigint, {AggregatePixelTypeSql}
        FROM {_rasterStatisticsTable} rs
        INNER JOIN {_rasterDataTable} rd ON rd.id = rs.raster_data_id
        WHERE rd.layer_id = @layerId
        GROUP BY rs.band_number
        ORDER BY rs.band_number
        """;

    private async Task<List<RasterStatistics>> ReadPersistedLayerRangeAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        await using var command = source.Connection.CreateCommand();
        command.CommandText = ReadPersistedLayerRangeSql();
        AddParameter(command, "@layerId", source.LayerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadStatisticsRowsAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    private static List<RasterStatistics> UnionRangesByBand(IEnumerable<RasterStatistics> ranges)
        => [.. ranges
            .GroupBy(static range => range.Band)
            .OrderBy(static band => band.Key)
            .Select(static band => new RasterStatistics
            {
                Band = band.Key,
                MinValue = band.Min(static range => range.MinValue),
                MaxValue = band.Max(static range => range.MaxValue),
                PixelType = band.Select(static range => range.PixelType)
                    .FirstOrDefault(DefaultDisplayStretch.IsFloatingPointPixelType)
                    ?? band.Select(static range => range.PixelType).FirstOrDefault(static pt => pt is not null)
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

    private string ReadPersistedSourceRangeSql() => $"""
        SELECT rs.band_number, MIN(rs.min_value), MAX(rs.max_value), NULL::double precision, NULL::double precision,
               NULL::bigint, NULL::bigint, {AggregatePixelTypeSql}
        FROM {_rasterStatisticsTable} rs
        INNER JOIN {_rasterDataTable} rd ON rd.id = rs.raster_data_id
        WHERE rd.layer_id = @layerId
          AND rs.raster_data_id = ANY(@rasterIds)
        GROUP BY rs.band_number
        ORDER BY rs.band_number
        """;

    private async Task<List<RasterStatistics>> ReadPersistedSourceRangeAsync(
        SourceRangeRequest source,
        CancellationToken cancellationToken)
    {
        await using var command = source.Connection.CreateCommand();
        command.CommandText = ReadPersistedSourceRangeSql();
        AddParameter(command, "@layerId", source.LayerId);
        AddParameter(command, "@rasterIds", source.RasterIds);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadStatisticsRowsAsync(reader, cancellationToken).ConfigureAwait(false);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal enum MapDisplayStretchMode
{
    Unknown,
    ByteRange,
    Stretched
}

internal readonly record struct MapDisplayStretch(MapDisplayStretchMode Mode, IReadOnlyList<StretchBounds>? Bounds)
{
    internal static MapDisplayStretch Unknown => new(MapDisplayStretchMode.Unknown, null);

    internal static MapDisplayStretch ByteRange => new(MapDisplayStretchMode.ByteRange, null);

    internal static MapDisplayStretch Stretched(IReadOnlyList<StretchBounds> bounds)
        => new(MapDisplayStretchMode.Stretched, bounds);
}

internal sealed class PostgresRasterMapRenderer : IRasterMapRenderer
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostgresRasterMapRenderer> _logger;
    private readonly MapRenderTables _tables;
    private readonly string _rasterStatisticsTable;

    public PostgresRasterMapRenderer(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ILogger<PostgresRasterMapRenderer> logger,
        string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _tables = new MapRenderTables(SchemaSearchPath.QualifyTable("raster_data", schemaName), new RasterBlockSql(schemaName));
        _rasterStatisticsTable = SchemaSearchPath.QualifyTable("raster_statistics", schemaName);
    }

    public async Task<RasterResult> RenderCollectionMapAsync(int layerId, MapRenderRequest request, CancellationToken cancellationToken = default)
    {
        return await RenderMapAsync(new[] { layerId }, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RasterResult> RenderDatasetMapAsync(int[] layerIds, MapRenderRequest request, CancellationToken cancellationToken = default)
    {
        return await RenderMapAsync(layerIds, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RasterResult> RenderStyledMapAsync(int layerId, string styleId, MapRenderRequest request, CancellationToken cancellationToken = default)
    {
        PostgresRasterLog.RasterOperationWarning(_logger, "RenderStyledMapAsync",
            $"Style '{styleId}' is not supported for raster layer {layerId}");
        throw new NotSupportedException("Style-based rendering is not currently supported for raster map output.");
    }

    internal static MapRenderSql BuildRenderSql(
        MapRenderTables tables,
        int[] layerIds,
        MapRenderRequest request)
        => PostgresRasterMapSqlBuilder.BuildRenderSql(tables, layerIds, request);

    internal static MapRenderSql BuildRenderSql(
        MapRenderTables tables,
        int[] layerIds,
        (MapRenderRequest Request, MapDisplayStretch DisplayStretch) render)
        => PostgresRasterMapSqlBuilder.BuildRenderSql(tables, layerIds, render);

    private async Task<RasterResult> RenderMapAsync(int[] layerIds, MapRenderRequest request, CancellationToken cancellationToken)
    {
        var contentType = request.Format.ToContentType();
        if (layerIds.Length == 0)
        {
            return CreateEmptyResult(request, contentType, request.Crs);
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var displayStretch = request.Format is RasterFormat.PNG or RasterFormat.JPEG
            ? await ReadDisplayStretchAsync(connection, layerIds, cancellationToken).ConfigureAwait(false)
            : MapDisplayStretch.Unknown;
        var renderSql = PostgresRasterMapSqlBuilder.BuildRenderSql(_tables, layerIds, (request, displayStretch));
        await using var command = connection.CreateCommand();
        command.CommandText = renderSql.CommandText;
        foreach (var (name, value) in renderSql.Parameters)
        {
            AddParameter(command, name, value);
        }

        try
        {
            return await ReadMapResultAsync(command, (request, contentType, renderSql.EffectiveOutputSrid), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsRasterStorageUnavailable(ex))
        {
            // Only a feature-only install (no postgis_raster) renders an empty image. A missing
            // table on a raster-enabled install is a broken schema and fails like other raster reads.
            if (await PostgresRasterStorageProbe.IsInstalledAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }

            PostgresRasterLog.RasterStorageUnavailable(_logger, ex, _tables.RasterData);
            return CreateEmptyResult(request, contentType, renderSql.EffectiveOutputSrid);
        }
    }

    private static async Task<RasterResult> ReadMapResultAsync(
        DbCommand command,
        (MapRenderRequest Request, string ContentType, int? EffectiveOutputSrid) output,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return CreateEmptyResult(output.Request, output.ContentType, output.EffectiveOutputSrid);
        }

        var dataOrd = reader.GetOrdinal("data");
        var sridOrd = reader.GetOrdinal("srid");
        var data = reader.IsDBNull(dataOrd) ? Array.Empty<byte>() : (byte[])reader[dataOrd];
        var srid = reader.IsDBNull(sridOrd) ? output.EffectiveOutputSrid : reader.GetInt32(sridOrd);
        var extent = ReadOptionalExtent(reader, srid);

        return new RasterResult
        {
            Data = data,
            ContentType = output.ContentType,
            Width = output.Request.Width,
            Height = output.Request.Height,
            Srid = srid,
            Extent = extent
        };
    }

    private static RasterExtent? ReadOptionalExtent(DbDataReader reader, int? srid)
    {
        var xminOrd = reader.GetOrdinal("xmin");
        var yminOrd = reader.GetOrdinal("ymin");
        var xmaxOrd = reader.GetOrdinal("xmax");
        var ymaxOrd = reader.GetOrdinal("ymax");
        if (reader.IsDBNull(xminOrd) || reader.IsDBNull(yminOrd) ||
            reader.IsDBNull(xmaxOrd) || reader.IsDBNull(ymaxOrd))
        {
            return null;
        }

        return new RasterExtent
        {
            XMin = reader.GetDouble(xminOrd),
            YMin = reader.GetDouble(yminOrd),
            XMax = reader.GetDouble(xmaxOrd),
            YMax = reader.GetDouble(ymaxOrd),
            Srid = srid
        };
    }

    private static RasterResult CreateEmptyResult(MapRenderRequest request, string contentType, int? srid)
        => new()
        {
            Data = Array.Empty<byte>(),
            ContentType = contentType,
            Width = request.Width,
            Height = request.Height,
            Srid = srid
        };

    private string ReadDisplayStretchBoundsSql() => $"""
        SELECT rs.band_number, MIN(rs.min_value), MAX(rs.max_value),
               EXISTS (
                   SELECT 1
                   FROM {_tables.RasterData} uncovered
                   WHERE uncovered.layer_id = ANY(@layerIds)
                     AND NOT EXISTS (SELECT 1 FROM {_rasterStatisticsTable} own WHERE own.raster_data_id = uncovered.id)
               ) AS has_raster_without_statistics,
               {PostgresRasterStore.AggregatePixelTypeSql}
        FROM {_rasterStatisticsTable} rs
        INNER JOIN {_tables.RasterData} rd ON rd.id = rs.raster_data_id
        WHERE rd.layer_id = ANY(@layerIds)
        GROUP BY rs.band_number
        ORDER BY rs.band_number
        """;

    private async Task<MapDisplayStretch> ReadDisplayStretchAsync(
        DbConnection connection,
        int[] layerIds,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = ReadDisplayStretchBoundsSql();
            AddParameter(command, "@layerIds", layerIds);

            var stats = new List<RasterStatistics>();
            var hasRasterWithoutStatistics = false;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hasRasterWithoutStatistics = reader.GetBoolean(3);
                if (!reader.IsDBNull(1) && !reader.IsDBNull(2))
                {
                    stats.Add(new RasterStatistics
                    {
                        Band = reader.GetInt32(0),
                        MinValue = reader.GetDouble(1),
                        MaxValue = reader.GetDouble(2),
                        PixelType = reader.IsDBNull(4) ? null : reader.GetString(4)
                    });
                }
            }

            var colorBands = stats.Count > DefaultDisplayStretch.ColorBands ? stats[..DefaultDisplayStretch.ColorBands] : stats;
            return hasRasterWithoutStatistics ? ResolvePartlyMeasuredStretch(colorBands) : ResolveMeasuredStretch(colorBands);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return MapDisplayStretch.Unknown;
        }
    }

    // The range of the measured rasters would saturate one whose values were never measured.
    private static MapDisplayStretch ResolvePartlyMeasuredStretch(List<RasterStatistics> colorBands)
        => DefaultDisplayStretch.ExceedsByteRange(colorBands) ? ResolveMeasuredStretch(colorBands) : MapDisplayStretch.Unknown;

    private static MapDisplayStretch ResolveMeasuredStretch(List<RasterStatistics> colorBands)
    {
        if (colorBands.Count == 0)
        {
            return MapDisplayStretch.Unknown;
        }

        return DefaultDisplayStretch.Resolve(colorBands) is { Count: > 0 } bounds
            ? MapDisplayStretch.Stretched(bounds)
            : MapDisplayStretch.ByteRange;
    }

    private static bool IsRasterStorageUnavailable(PostgresException exception)
        => exception.SqlState == PostgresErrorCodes.UndefinedTable &&
            (string.Equals(exception.TableName, "raster_data", StringComparison.OrdinalIgnoreCase) ||
             exception.MessageText.Contains("raster_data", StringComparison.OrdinalIgnoreCase));

    internal static string[] BuildGdalCreationOptions(string formatName, MapRenderRequest request)
    {
        var options = new List<string>();

        if (formatName == "JPEG" && request.Quality.HasValue)
        {
            var quality = PostgresRasterGdalOptions.ClampJpegQuality(request.Quality.Value);
            options.Add(string.Create(CultureInfo.InvariantCulture, $"QUALITY={quality}"));
        }
        else if (formatName == "GTiff" && request.Quality.HasValue)
        {
            // GTiff uses JPEG compression with JPEG_QUALITY for lossy output
            options.Add("COMPRESS=JPEG");
            var quality = PostgresRasterGdalOptions.ClampJpegQuality(request.Quality.Value);
            options.Add(string.Create(CultureInfo.InvariantCulture, $"JPEG_QUALITY={quality}"));
        }

        return options.ToArray();
    }

    private static void AddParameter(DbCommand command, string name, object value)
        => command.AddParameter(name, value);
}

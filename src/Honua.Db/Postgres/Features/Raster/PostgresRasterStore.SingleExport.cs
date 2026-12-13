// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

// Steps of a single-raster export that sit beside the PostGIS pipeline.
internal sealed partial class PostgresRasterStore
{
    private sealed record SingleRasterExport(int LayerId, long RasterId, RasterQuery Query);

    // Samples stored blocks in process when the request is one the block window can serve.
    private async Task<(RasterResult? Image, bool NeedsStatistics)> TryExportStoredBlocksAsync(
        DbConnection connection, SingleRasterExport export, CancellationToken cancellationToken)
    {
        if (RasterNativeBlockWindow.Plan(export.Query) is not { } window)
        {
            return default;
        }

        var request = new NativeBlockExport(export.LayerId, export.RasterId, window);
        var attempt = await _nativeBlockWindow.TryExportAsync(
            connection, request, cancellationToken).ConfigureAwait(false);
        if (attempt.Image is { } result)
        {
            PostgresRasterLog.ImageExported(
                _logger, export.LayerId, export.RasterId, result.Width, result.Height, result.Data.Length);
        }

        return attempt;
    }

    private RasterResult RasterNotFound(SingleRasterExport export)
    {
        PostgresRasterLog.RasterNotFound(_logger, export.LayerId, export.RasterId);
        return new RasterResult
        {
            Data = Array.Empty<byte>(),
            ContentType = export.Query.OutputFormat.ToContentType(),
            Width = 0,
            Height = 0
        };
    }

    private void ValidateEmptyExtentQuery(RasterQuery query)
    {
        if (query.ClipRegion is not { Inverted: false })
        {
            throw new ArgumentException(
                "An empty-extent export requires a non-inverted clip region.", nameof(query));
        }

        if (query.OutputWidth is not > 0 || query.OutputHeight is not > 0)
        {
            throw new ArgumentException(
                "An empty-extent export requires positive output dimensions.", nameof(query));
        }

        var formatName = query.OutputFormat.ToGdalDriverName();
        if (query.OutputFormat != RasterFormat.Raw && !_allowedOutputFormats.Contains(formatName))
        {
            throw new ArgumentException($"Unsupported GDAL driver name: {formatName}");
        }
    }

    private async Task<object?> ReadEmptyExtentReferenceIdAsync(
        DbConnection connection, int layerId, CancellationToken cancellationToken)
    {
        await using var referenceCommand = connection.CreateCommand();
        referenceCommand.CommandText = $"""
            SELECT id
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId AND band_count > 0
            LIMIT 1
            """;
        AddParameter(referenceCommand, "@layerId", layerId);
        return await ReadUnlessRasterStorageMissingAsync(
            connection, () => referenceCommand.ExecuteScalarAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    // A single raster's framed native TIFF can discard surplus block pixels before union.
    private string BuildSingleExportPixels(RasterQuery query)
        => query.ClipRegion is { Inverted: false } clip && RasterNativeBlockWindow.IsNativeFramedTiff(query)
            ? _blocks.NativeExportWindow("rd", AoiGeometry(clip.Srid))
            : BuildExportPixels(query);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.TileCachePackage.Abstractions;
using Honua.Core.Features.TileCachePackage.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.TileCachePackage.Services;

public sealed partial class TileCachePackageImportService
{
    private const string StyleIdentifier = "default";

    private readonly ITileCachePackageReader _reader;
    private readonly IOgcTileCacheSink _sink;
    private readonly ILogger<TileCachePackageImportService> _logger;

    public TileCachePackageImportService(
        ITileCachePackageReader reader,
        IOgcTileCacheSink sink,
        ILogger<TileCachePackageImportService> logger)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<TileCachePackageImportResult> ImportAsync(
        TileCachePackageImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.TilesetId))
        {
            throw new ArgumentException("A tileset identifier is required.", nameof(request));
        }

        if (!_reader.CanRead(request.FileName))
        {
            throw new ArgumentException(
                $"'{request.FileName}' is not a supported tile-cache package (.tpk/.tpkx/.vtpk).",
                nameof(request));
        }

        if (!request.Package.CanSeek)
        {
            throw new ArgumentException("Tile-cache package stream must be seekable.", nameof(request));
        }

        request.Package.Position = 0;
        var descriptor = await _reader.ReadDescriptorAsync(request.Package, cancellationToken).ConfigureAwait(false);

        var minZoom = Math.Max(request.MinZoom ?? descriptor.MinLevel, descriptor.MinLevel);
        var maxZoom = Math.Min(request.MaxZoom ?? descriptor.MaxLevel, descriptor.MaxLevel);
        if (maxZoom < minZoom)
        {
            throw new ArgumentException("Resolved maxZoom is below minZoom for this package.", nameof(request));
        }

        var dataType = descriptor.DataType == TileCacheDataType.Vector ? "vector" : "raster";
        var sourceUrl = $"tpk:{request.FileName}";

        Log.ImportStarted(_logger, request.TilesetId, descriptor.StorageFormat.ToString(), dataType, minZoom, maxZoom, request.DryRun);

        if (request.DryRun)
        {
            return new TileCachePackageImportResult
            {
                Success = true,
                TileCacheId = null,
                StorageFormat = descriptor.StorageFormat.ToString(),
                DataType = dataType,
                ContentType = descriptor.ContentType,
                TileMatrixSet = descriptor.TileMatrixSetIdentifier,
                MinZoom = minZoom,
                MaxZoom = maxZoom,
                TilesImported = 0,
                TilesSkipped = 0,
                DryRun = true,
                Assumption = descriptor.Assumption
            };
        }

        request.Package.Position = 0;
        var tiles = _reader.ReadTilesAsync(request.Package, descriptor, minZoom, maxZoom, cancellationToken);
        var replacement = await _sink.ReplaceCacheAsync(
            new OgcTileCacheDescriptor
            {
                LayerIdentifier = request.TilesetId,
                TileMatrixSetIdentifier = descriptor.TileMatrixSetIdentifier,
                SourceServiceUrl = sourceUrl,
                TileFormat = descriptor.ContentType,
                StyleIdentifier = StyleIdentifier,
                MinZoom = minZoom,
                MaxZoom = maxZoom,
                DataType = dataType,
                Title = descriptor.Title
            },
            RequireAnyTileAsync(tiles, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        Log.ImportCompleted(_logger, replacement.TileCacheId, replacement.TilesWritten);

        return new TileCachePackageImportResult
        {
            Success = true,
            TileCacheId = replacement.TileCacheId,
            StorageFormat = descriptor.StorageFormat.ToString(),
            DataType = dataType,
            ContentType = descriptor.ContentType,
            TileMatrixSet = descriptor.TileMatrixSetIdentifier,
            MinZoom = minZoom,
            MaxZoom = maxZoom,
            TilesImported = replacement.TilesWritten,
            TilesSkipped = 0,
            DryRun = false,
            Assumption = descriptor.Assumption
        };
    }

    // Fails before the replacement commits, so a package without tiles does not empty the cache.
    private static async IAsyncEnumerable<TileCachePackageTile> RequireAnyTileAsync(
        IAsyncEnumerable<TileCachePackageTile> tiles, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var any = false;
        await foreach (var tile in tiles.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            any = true;
            yield return tile;
        }

        if (!any)
        {
            throw new InvalidDataException("The tile-cache package holds no tiles in the requested zoom range.");
        }
    }

    private static partial class Log
    {
        [LoggerMessage(7970, LogLevel.Information,
            "Tile-cache package import started for tileset {TilesetId}: format {StorageFormat}, type {DataType}, zoom {MinZoom}-{MaxZoom}, dryRun {DryRun}")]
        public static partial void ImportStarted(ILogger logger, string tilesetId, string storageFormat, string dataType, int minZoom, int maxZoom, bool dryRun);

        [LoggerMessage(7971, LogLevel.Information,
            "Tile-cache package import completed for cache {TileCacheId}: {Imported} tiles")]
        public static partial void ImportCompleted(ILogger logger, string tileCacheId, int imported);
    }
}

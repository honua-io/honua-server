// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Raster;

internal static partial class PostgresRasterImportLog
{
    [LoggerMessage(
        EventId = 7850,
        Level = LogLevel.Information,
        Message = "Starting raster import for layer {LayerId}: file={FileName}, format={Format}")]
    public static partial void ImportStarted(ILogger logger, int layerId, string fileName, SupportedRasterFormat format);

    [LoggerMessage(
        EventId = 7851,
        Level = LogLevel.Information,
        Message = "Raster ingested: id={RasterId}, {Width}x{Height}, {BandCount} bands, SRID={Srid}")]
    public static partial void RasterIngested(ILogger logger, long rasterId, int width, int height, int bandCount, int srid);

    [LoggerMessage(
        EventId = 7852,
        Level = LogLevel.Information,
        Message = "Statistics computed for raster {RasterId}: {BandCount} bands")]
    public static partial void StatisticsComputed(ILogger logger, long rasterId, int bandCount);

    [LoggerMessage(
        EventId = 7853,
        Level = LogLevel.Information,
        Message = "Tiles pre-generated for raster {RasterId}: {TileCount} tiles across {ZoomLevels} zoom levels")]
    public static partial void TilesPreGenerated(ILogger logger, long rasterId, int tileCount, int zoomLevels);

    [LoggerMessage(
        EventId = 7854,
        Level = LogLevel.Information,
        Message = "Raster import completed: id={RasterId}, layer={LayerId}, duration={DurationSeconds:F2}s")]
    public static partial void ImportCompleted(ILogger logger, long rasterId, int layerId, double durationSeconds);

    [LoggerMessage(
        EventId = 7855,
        Level = LogLevel.Error,
        Message = "Raster import failed for layer {LayerId}: file={FileName}")]
    public static partial void ImportFailed(ILogger logger, Exception ex, int layerId, string fileName);

    [LoggerMessage(
        EventId = 7856,
        Level = LogLevel.Warning,
        Message = "Raster import rejected for layer {LayerId}: incoming SRID={NewSrid}/bands={NewBandCount} does not match layer canonical SRID={ExpectedSrid}/bands={ExpectedBandCount}")]
    public static partial void HomogeneityRejected(
        ILogger logger,
        int layerId,
        int newSrid,
        int newBandCount,
        int expectedSrid,
        int expectedBandCount);

    [LoggerMessage(
        EventId = 7857,
        Level = LogLevel.Information,
        Message = "Overview pyramids built for raster {RasterId}: {BuiltCount} of {RequestedCount} requested factors")]
    public static partial void OverviewsBuilt(ILogger logger, long rasterId, int builtCount, int requestedCount);

    [LoggerMessage(
        EventId = 7860,
        Level = LogLevel.Warning,
        Message = "Raster import phase '{Phase}' failed for layer {LayerId}, raster {RasterId}; the import continues without it")]
    public static partial void BestEffortPhaseFailed(ILogger logger, Exception ex, string phase, int layerId, long rasterId);
}

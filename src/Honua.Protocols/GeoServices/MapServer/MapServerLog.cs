// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerLog
{
    [LoggerMessage(
        EventId = 5401,
        Level = LogLevel.Information,
        Message = "MapServer export requested: {ServiceId} with size {Width}x{Height}")]
    public static partial void ExportRequested(ILogger logger, string serviceId, int width, int height);

    [LoggerMessage(
        EventId = 5402,
        Level = LogLevel.Information,
        Message = "MapServer export completed: {ServiceId} rendered {FeatureCount} features in {ElapsedMs}ms")]
    public static partial void ExportCompleted(ILogger logger, string serviceId, int featureCount, double elapsedMs);

    [LoggerMessage(
        EventId = 5403,
        Level = LogLevel.Error,
        Message = "MapServer export failed: {ServiceId}: {ErrorMessage}")]
    public static partial void ExportFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5411,
        Level = LogLevel.Information,
        Message = "MapServer identify requested: {ServiceId} at ({X},{Y})")]
    public static partial void IdentifyRequested(ILogger logger, string serviceId, string x, string y);

    [LoggerMessage(
        EventId = 5412,
        Level = LogLevel.Information,
        Message = "MapServer identify completed: {ServiceId} found {ResultCount} results")]
    public static partial void IdentifyCompleted(ILogger logger, string serviceId, int resultCount);

    [LoggerMessage(
        EventId = 5413,
        Level = LogLevel.Error,
        Message = "MapServer identify failed: {ServiceId}: {ErrorMessage}")]
    public static partial void IdentifyFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5421,
        Level = LogLevel.Information,
        Message = "MapServer legend requested: {ServiceId}")]
    public static partial void LegendRequested(ILogger logger, string serviceId);

    [LoggerMessage(
        EventId = 5422,
        Level = LogLevel.Information,
        Message = "MapServer legend completed: {ServiceId} with {LayerCount} layers")]
    public static partial void LegendCompleted(ILogger logger, string serviceId, int layerCount);

    [LoggerMessage(
        EventId = 5423,
        Level = LogLevel.Error,
        Message = "MapServer legend failed: {ServiceId}: {ErrorMessage}")]
    public static partial void LegendFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5424,
        Level = LogLevel.Warning,
        Message = "MapServer legend truncated: {ServiceId} layer {LayerId} reached limit {MaxEntries}")]
    public static partial void LegendTruncated(ILogger logger, string serviceId, int layerId, int maxEntries);

    [LoggerMessage(
        EventId = 5430,
        Level = LogLevel.Information,
        Message = "MapServer find requested: {ServiceId} searchText={SearchText}")]
    public static partial void FindRequested(ILogger logger, string serviceId, string searchText);

    [LoggerMessage(
        EventId = 5431,
        Level = LogLevel.Information,
        Message = "MapServer find completed: {ServiceId} found {ResultCount} results")]
    public static partial void FindCompleted(ILogger logger, string serviceId, int resultCount);

    [LoggerMessage(
        EventId = 5432,
        Level = LogLevel.Error,
        Message = "MapServer find failed: {ServiceId}: {ErrorMessage}")]
    public static partial void FindFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5433,
        Level = LogLevel.Information,
        Message = "MapServer generateKml requested: {ServiceId} format={Format}")]
    public static partial void GenerateKmlRequested(ILogger logger, string serviceId, string format);

    [LoggerMessage(
        EventId = 5434,
        Level = LogLevel.Information,
        Message = "MapServer generateKml completed: {ServiceId} wrote {PlacemarkCount} placemarks in {ElapsedMs}ms")]
    public static partial void GenerateKmlCompleted(ILogger logger, string serviceId, int placemarkCount, double elapsedMs);

    [LoggerMessage(
        EventId = 5435,
        Level = LogLevel.Error,
        Message = "MapServer generateKml failed: {ServiceId}: {ErrorMessage}")]
    public static partial void GenerateKmlFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5440,
        Level = LogLevel.Warning,
        Message = "PostGIS extent transform failed from SRID {FromSrid} to {ToSrid}")]
    public static partial void PostGisExtentTransformFailed(ILogger logger, int fromSrid, int toSrid, Exception exception);

    [LoggerMessage(
        EventId = 5450,
        Level = LogLevel.Information,
        Message = "MapServer tile requested: {ServiceId} z={Z} y={Y} x={X}")]
    public static partial void TileRequested(ILogger logger, string serviceId, int z, int y, int x);

    [LoggerMessage(
        EventId = 5451,
        Level = LogLevel.Information,
        Message = "MapServer tile completed: {ServiceId} rendered {FeatureCount} features in {ElapsedMs}ms")]
    public static partial void TileCompleted(ILogger logger, string serviceId, int featureCount, double elapsedMs);

    [LoggerMessage(
        EventId = 5452,
        Level = LogLevel.Error,
        Message = "MapServer tile failed: {ServiceId}: {ErrorMessage}")]
    public static partial void TileFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5460,
        Level = LogLevel.Information,
        Message = "MapServer exportTiles requested: {ServiceId} tileCount={TileCount}")]
    public static partial void ExportTilesRequested(ILogger logger, string serviceId, int tileCount);

    [LoggerMessage(
        EventId = 5461,
        Level = LogLevel.Information,
        Message = "MapServer exportTiles completed: {ServiceId} wrote {TileCount} tiles ({SizeBytes} bytes) in {ElapsedMs}ms")]
    public static partial void ExportTilesCompleted(ILogger logger, string serviceId, int tileCount, long sizeBytes, double elapsedMs);

    [LoggerMessage(
        EventId = 5462,
        Level = LogLevel.Error,
        Message = "MapServer exportTiles failed: {ServiceId}: {ErrorMessage}")]
    public static partial void ExportTilesFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5470,
        Level = LogLevel.Warning,
        Message = "MapServer temporal metadata skipped for layer {LayerId} ({LayerName})")]
    public static partial void TemporalExtentSkipped(
        ILogger logger,
        int layerId,
        string layerName,
        Exception exception);
}

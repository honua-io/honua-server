// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicLog
{
    [LoggerMessage(EventId = 5646, Level = LogLevel.Warning,
        Message = "OGC capabilities omitted layer {PublicationId}: {ErrorClass}")]
    public static partial void LayerOmitted(ILogger logger, string publicationId, string errorClass);

    [LoggerMessage(EventId = 5647, Level = LogLevel.Warning,
        Message = "OGC capabilities failed to record omission for protocol {Protocol}: {ErrorClass}")]
    public static partial void LayerOmissionRecordFailed(ILogger logger, string protocol, string errorClass);

    [LoggerMessage(
        EventId = 5640,
        Level = LogLevel.Information,
        Message = "OGC WMS {RequestType} requested: {ServiceId}")]
    public static partial void WmsRequested(ILogger logger, string serviceId, string requestType);

    [LoggerMessage(
        EventId = 5641,
        Level = LogLevel.Error,
        Message = "OGC WMS failed: {ServiceId}: {ErrorMessage}")]
    public static partial void WmsFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5644,
        Level = LogLevel.Warning,
        Message = "OGC capabilities: skipping time dimension for layer {LayerId} ({LayerName}); temporal extent resolution failed and the layer will be advertised without a TIME dimension")]
    public static partial void TemporalExtentSkipped(ILogger logger, int layerId, string layerName, Exception? exception = null);

    [LoggerMessage(
        EventId = 5642,
        Level = LogLevel.Information,
        Message = "OGC WMTS {RequestType} requested: {ServiceId}")]
    public static partial void WmtsRequested(ILogger logger, string serviceId, string requestType);

    [LoggerMessage(
        EventId = 5643,
        Level = LogLevel.Error,
        Message = "OGC WMTS failed: {ServiceId}: {ErrorMessage}")]
    public static partial void WmtsFailed(ILogger logger, string serviceId, string errorMessage, Exception? exception = null);

    [LoggerMessage(
        EventId = 5645,
        Level = LogLevel.Warning,
        Message = "OGC WMTS capabilities: skipping legend for layer {LayerId} ({LayerName}); style resolution failed")]
    public static partial void LegendSkipped(ILogger logger, int layerId, string layerName, Exception? exception = null);

    [LoggerMessage(
        EventId = 5647,
        Level = LogLevel.Warning,
        Message = "WMS FILTER translation failed for dataset {DatasetId}: {Reason}")]
    public static partial void WmsFilterTranslationFailed(ILogger logger, string datasetId, string reason);

    [LoggerMessage(
        EventId = 5648,
        Level = LogLevel.Warning,
        Message = "WMS COG tile read failed for registration {RegistrationId} at z{Zoom} row {Row} col {Column}")]
    public static partial void CogTileReadForMapFailed(ILogger logger, long registrationId, int zoom, int row, int column, Exception exception);

    [LoggerMessage(
        EventId = 5649,
        Level = LogLevel.Warning,
        Message = "WMS COG tile decode failed for registration {RegistrationId} at z{Zoom} row {Row} col {Column}")]
    public static partial void CogTileDecodeForMapFailed(ILogger logger, long registrationId, int zoom, int row, int column);

    [LoggerMessage(
        EventId = 5654,
        Level = LogLevel.Warning,
        Message = "WMS COG tile decode failed for layer {LayerId} at z{Zoom} row {Row} col {Column}")]
    public static partial void CogTileDecodeForLayerMapFailed(ILogger logger, int layerId, int zoom, int row, int column);
}

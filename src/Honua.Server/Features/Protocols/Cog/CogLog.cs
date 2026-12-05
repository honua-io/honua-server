// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Protocols.Cog;

internal static partial class CogLog
{
    [LoggerMessage(
        EventId = 7900,
        Level = LogLevel.Information,
        Message = "Registered COG '{Name}' (ID {RegistrationId}) for layer {LayerId}: {Provider}://{Bucket}/{ObjectKey}")]
    public static partial void CogRegistered(ILogger logger, string name, long registrationId, int layerId, string provider, string bucket, string objectKey);

    [LoggerMessage(
        EventId = 7901,
        Level = LogLevel.Information,
        Message = "Unregistered COG {RegistrationId}")]
    public static partial void CogUnregistered(ILogger logger, long registrationId);

    [LoggerMessage(
        EventId = 7902,
        Level = LogLevel.Information,
        Message = "Listed {Count} COG registrations")]
    public static partial void CogListRetrieved(ILogger logger, int count);

    [LoggerMessage(
        EventId = 7903,
        Level = LogLevel.Information,
        Message = "Metadata scan started for COG {RegistrationId}: {Provider}://{Bucket}/{ObjectKey}")]
    public static partial void MetadataScanStarted(ILogger logger, long registrationId, string provider, string bucket, string objectKey);

    [LoggerMessage(
        EventId = 7904,
        Level = LogLevel.Information,
        Message = "Metadata scan completed for COG {RegistrationId}: {Width}x{Height}, {BandCount} bands, {OverviewCount} overviews")]
    public static partial void MetadataScanCompleted(ILogger logger, long registrationId, int width, int height, int bandCount, int overviewCount);

    [LoggerMessage(
        EventId = 7905,
        Level = LogLevel.Error,
        Message = "Metadata scan failed for COG {RegistrationId}")]
    public static partial void MetadataScanFailed(ILogger logger, Exception ex, long registrationId);

    [LoggerMessage(
        EventId = 7906,
        Level = LogLevel.Information,
        Message = "COG tile served for registration {RegistrationId}: level={Level}, row={Row}, col={Col}, {DataSize} bytes (cache={CacheHit})")]
    public static partial void CogTileServed(ILogger logger, long registrationId, int level, int row, int col, int dataSize, string cacheHit);

    [LoggerMessage(
        EventId = 7907,
        Level = LogLevel.Debug,
        Message = "COG tile not found for registration {RegistrationId}: level={Level}, row={Row}, col={Col}")]
    public static partial void CogTileNotFound(ILogger logger, long registrationId, int level, int row, int col);

    [LoggerMessage(
        EventId = 7908,
        Level = LogLevel.Warning,
        Message = "Unsupported compression '{Compression}' in COG {RegistrationId}. JPEG passthrough and DEFLATE decompression are supported.")]
    public static partial void UnsupportedCompression(ILogger logger, string compression, long registrationId);

    [LoggerMessage(
        EventId = 7909,
        Level = LogLevel.Warning,
        Message = "COG {RegistrationId} uses CRS SRID {Srid} which is not EPSG:3857. Direct ImageServer tile serving requires EPSG:3857 with GoogleMapsCompatible alignment.")]
    public static partial void NonWebMercatorCrs(ILogger logger, long registrationId, int srid);

    [LoggerMessage(
        EventId = 7910,
        Level = LogLevel.Debug,
        Message = "COG {RegistrationId} cannot satisfy requested format {RequestedFormat} with native tile content type {ContentType}.")]
    public static partial void UnsupportedTileFormat(ILogger logger, long registrationId, string requestedFormat, string contentType);

    [LoggerMessage(
        EventId = 7912,
        Level = LogLevel.Warning,
        Message = "COG {RegistrationId} JPEG tile level={Level}, row={Row}, col={Col} is not a complete JPEG stream for its declared layout (missing tables, unsupported frame, or photometric/band mismatch); it is not served as image/jpeg.")]
    public static partial void UndecodableJpegTile(ILogger logger, long registrationId, int level, int row, int col);

    [LoggerMessage(
        EventId = 7927,
        Level = LogLevel.Warning,
        Message = "Refused COG registration for layer {LayerId}: {Code}")]
    public static partial void RegistrationRefused(ILogger logger, int layerId, string code);

    [LoggerMessage(
        EventId = 7928,
        Level = LogLevel.Warning,
        Message = "COG registration for layer {LayerId} could not read the source metadata; it is registered unscanned")]
    public static partial void RegistrationSourceUnreadable(ILogger logger, Exception ex, int layerId);

    [LoggerMessage(
        EventId = 7911,
        Level = LogLevel.Information,
        Message = "Resolved COG {RegistrationId} for GP from a {ObjectSize}-byte object using {RangeCount} ETag-conditional header ranges ({RequestedBytes} bytes requested, {ReceivedBytes} bytes received); no pixel payload was materialized")]
    public static partial void RasterSourceHeaderProbed(
        ILogger logger,
        long registrationId,
        long objectSize,
        int rangeCount,
        long requestedBytes,
        long receivedBytes);
}

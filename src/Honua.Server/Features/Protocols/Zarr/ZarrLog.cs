// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Protocols.Zarr;

internal static partial class ZarrLog
{
    [LoggerMessage(
        EventId = 7920,
        Level = LogLevel.Information,
        Message = "Registered Zarr store '{Name}' (ID {RegistrationId}) for layer {LayerId}: {Provider}://{Bucket}/{RootPath}")]
    public static partial void ZarrRegistered(ILogger logger, string name, long registrationId, int layerId, string provider, string bucket, string rootPath);

    [LoggerMessage(
        EventId = 7921,
        Level = LogLevel.Information,
        Message = "Unregistered Zarr store {RegistrationId}")]
    public static partial void ZarrUnregistered(ILogger logger, long registrationId);

    [LoggerMessage(
        EventId = 7922,
        Level = LogLevel.Information,
        Message = "Listed {Count} Zarr registrations")]
    public static partial void ZarrListRetrieved(ILogger logger, int count);

    [LoggerMessage(
        EventId = 7923,
        Level = LogLevel.Information,
        Message = "Zarr metadata scan started for {RegistrationId}: {Provider}://{Bucket}/{RootPath}")]
    public static partial void MetadataScanStarted(ILogger logger, long registrationId, string provider, string bucket, string rootPath);

    [LoggerMessage(
        EventId = 7924,
        Level = LogLevel.Information,
        Message = "Zarr metadata scan completed for {RegistrationId}: {VariableCount} variables, SRID {Srid}")]
    public static partial void MetadataScanCompleted(ILogger logger, long registrationId, int variableCount, int srid);

    [LoggerMessage(
        EventId = 7925,
        Level = LogLevel.Error,
        Message = "Zarr metadata scan failed for {RegistrationId}")]
    public static partial void MetadataScanFailed(ILogger logger, Exception ex, long registrationId);

    [LoggerMessage(
        EventId = 7926,
        Level = LogLevel.Debug,
        Message = "Rendered datacube tile for layer {LayerId} variable '{Variable}' at {Z}/{X}/{Y} ({Bytes} bytes)")]
    public static partial void DatacubeTileRendered(ILogger logger, int layerId, string variable, int z, int x, int y, int bytes);

    [LoggerMessage(
        EventId = 7927,
        Level = LogLevel.Information,
        Message = "Active IZarrStore implementation: {Implementation}")]
    public static partial void ZarrStoreSelected(ILogger logger, string implementation);

    [LoggerMessage(
        EventId = 7928,
        Level = LogLevel.Information,
        Message = "Zarr metadata scan superseded by a newer root version for {RegistrationId}")]
    public static partial void MetadataScanSuperseded(ILogger logger, long registrationId);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Domain;

// Raster storage is optional: a feature-only install has no raster tables, and a database can
// disable the GDAL drivers raster files pass through. Writes that need them raise this so
// callers answer with an operator action instead of an internal error or a bad-file reply.
public sealed class RasterStorageUnavailableException : Exception
{
    public const string CapabilityMessage =
        "Raster storage isn't installed on this server: the database has no postgis_raster extension. " +
        "Enable postgis_raster and restart the server to import rasters.";

    public RasterStorageUnavailableException()
        : base(CapabilityMessage)
    {
    }

    public static string DisabledGdalDriversMessage(IEnumerable<string> disabledDrivers) =>
        "Raster import and rendering are unavailable on this server: the database has these PostGIS GDAL drivers " +
        $"disabled: {string.Join(", ", disabledDrivers)}. Enable them in the postgis.gdal_enabled_drivers database " +
        "setting, then retry.";

    public static RasterStorageUnavailableException ForDisabledGdalDrivers(IEnumerable<string> disabledDrivers)
        => new(DisabledGdalDriversMessage(disabledDrivers));

    public RasterStorageUnavailableException(string message)
        : base(message)
    {
    }

    public RasterStorageUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Abstractions;

// Raster storage is optional: a feature-only install has no raster extension, so it
// cannot serve ImageServer, coverages, WCS, terrain or elevation.
public interface IRasterStorageAvailability
{
    Task<bool> IsInstalledAsync(CancellationToken cancellationToken);

    // The GDAL drivers raster import and rendering need that the database has disabled.
    Task<IReadOnlyList<string>> FindDisabledGdalDriversAsync(CancellationToken cancellationToken);
}

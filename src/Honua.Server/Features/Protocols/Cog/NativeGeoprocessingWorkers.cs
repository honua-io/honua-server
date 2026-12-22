// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Features.Protocols.Cog;

// GDAL promotions (reproject, transcode, retile) run only on a native worker, so a default install,
// which has none, does not offer them.
internal sealed class NativeGeoprocessingWorkers(RuntimeProfileAvailability availability)
{
    public async Task<string?> PromotionProcessIdAsync(string? processId, CancellationToken cancellationToken)
        => processId is not null
            && await availability.ServesGeoprocessingAsync(RuntimeProfiles.Native, cancellationToken).ConfigureAwait(false)
                ? processId
                : null;
}

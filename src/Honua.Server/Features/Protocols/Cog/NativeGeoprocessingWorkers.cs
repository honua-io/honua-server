// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Features.Protocols.Cog;

// GDAL promotions (reproject, transcode, retile) run only on a native worker. A default install
// registers the managed serving image alone, so they are offered only when a native geoprocessing
// workload is registered.
internal sealed class NativeGeoprocessingWorkers(IExecutionJobDefinitionRegistry? workloads = null)
{
    public async Task<bool> AreRegisteredAsync(CancellationToken cancellationToken)
    {
        if (workloads is null)
        {
            return false;
        }

        var definitions = await workloads.ListAsync(cancellationToken).ConfigureAwait(false);
        return definitions.Any(definition =>
            definition.Kind == ExecutionJobKind.Geoprocessing
            && string.Equals(RuntimeProfiles.Normalize(definition.RuntimeProfile), RuntimeProfiles.Native, StringComparison.Ordinal));
    }

    public async Task<string?> PromotionProcessIdAsync(string? processId, CancellationToken cancellationToken)
        => processId is not null && await AreRegisteredAsync(cancellationToken).ConfigureAwait(false) ? processId : null;
}

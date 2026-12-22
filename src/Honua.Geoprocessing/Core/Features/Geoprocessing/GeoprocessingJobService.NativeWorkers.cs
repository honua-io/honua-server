// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal sealed partial class GeoprocessingJobService
{
    // A raster plan routed to the GPU runtime does not use the native worker; that route has its own checks.
    private bool RoutesToGpuRuntime(
        AnalysisPlan plan, ClaimsPrincipal principal, IReadOnlyDictionary<string, string>? protocolMetadata)
        => RasterGpuRoutingPolicy.IsRasterOrSurfacePlan(plan)
            && string.Equals(
                RasterGpuRoutingPolicy.Evaluate(
                    plan,
                    _gpuPacksOptions?.CurrentValue ?? new GpuPacksOptions(),
                    IsGpuRasterEntitled(),
                    gpuSlotAvailable: true,
                    protocolMetadata,
                    isAdminOverride: principal.IsInRole("admin")).SelectedRuntime,
                RuntimeProfiles.GpuPack,
                StringComparison.Ordinal);

    private async Task EnsureNativeWorkerAsync(
        AnalysisPlan plan, IProcessCatalog processCatalog, CancellationToken cancellationToken)
    {
        if (await FindUnservedNativeProcessAsync(plan, processCatalog, cancellationToken).ConfigureAwait(false) is { } processId)
        {
            throw NativeWorkerMissing(processId);
        }
    }

    private static GeoprocessingValidationException NativeWorkerMissing(string processId)
        => new(RuntimeProfileAvailability.DescribeMissingWorker(processId, RuntimeProfiles.Native));

    private async Task<string?> FindUnservedNativeProcessAsync(
        AnalysisPlan plan, IProcessCatalog processCatalog, CancellationToken cancellationToken)
        => ResolveRuntimeRequirement(plan, processCatalog) is { RuntimeProfile: RuntimeProfiles.Native } requirement
            && !await _dispatcher.HasNativeWorkerAsync(cancellationToken).ConfigureAwait(false)
                ? requirement.ProcessId
                : null;

    private readonly record struct RuntimeRequirement(string ProcessId, string RuntimeProfile);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

// Whether anything in this installation can run a job of a runtime profile. A registered workload that
// declares the profile counts whether or not its worker is up; otherwise a worker must have announced
// the profile recently. The server itself runs managed work.
internal sealed class RuntimeProfileAvailability(
    IExecutionJobDefinitionRegistry? workloads = null,
    IJobWorkerPresence? presence = null)
{
    public async Task<IReadOnlySet<string>> ListConfiguredLocalProfilesAsync(CancellationToken cancellationToken)
        => await ListProfilesAsync(
            static workload => string.Equals(workload.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal),
            cancellationToken).ConfigureAwait(false);

    public async Task<bool> ServesGeoprocessingAsync(string? runtimeProfile, CancellationToken cancellationToken)
        => await LocalQueueServesAsync(runtimeProfile, cancellationToken).ConfigureAwait(false)
            || (await ListProfilesAsync(
                static workload => workload.Kind == ExecutionJobKind.Geoprocessing,
                cancellationToken).ConfigureAwait(false)).Contains(RuntimeProfiles.Normalize(runtimeProfile));

    public async Task<bool> LocalQueueServesAsync(string? runtimeProfile, CancellationToken cancellationToken)
    {
        var profile = RuntimeProfiles.Normalize(runtimeProfile);
        return string.Equals(profile, RuntimeProfiles.Managed, StringComparison.Ordinal)
            || (await ListConfiguredLocalProfilesAsync(cancellationToken).ConfigureAwait(false)).Contains(profile)
            || (presence is not null && await presence.HasRecentWorkerAsync(profile, cancellationToken).ConfigureAwait(false));
    }

    public static string DescribeMissingWorker(string operation, string? runtimeProfile)
    {
        var profile = RuntimeProfiles.Normalize(runtimeProfile);
        var worker = string.Equals(profile, RuntimeProfiles.Native, StringComparison.Ordinal)
            ? "a native GDAL worker"
            : $"a worker for runtime profile '{profile}'";
        return $"Operation '{operation}' needs {worker}, and this installation has none. "
            + $"Run that worker against the system database, or register a workload with runtime profile '{profile}' "
            + "under ControlPlane:ExecutionWorkloads.";
    }

    private async Task<HashSet<string>> ListProfilesAsync(
        Func<ExecutionJobDefinition, bool> matches, CancellationToken cancellationToken)
    {
        var definitions = workloads is null ? [] : await workloads.ListAsync(cancellationToken).ConfigureAwait(false);
        return definitions
            .Where(matches)
            .Select(static definition => RuntimeProfiles.Normalize(definition.RuntimeProfile))
            .ToHashSet(StringComparer.Ordinal);
    }
}

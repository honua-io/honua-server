// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Geoprocessing.Release;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

internal sealed record ActiveManagedPackRelease(
    GpProcessBinding Binding,
    GpProcessReleaseRecord Release,
    GpReleaseManagedPack Pack,
    ProcessDefinition Definition);

/// <summary>
/// Projects active, release-pinned GPU packs (<c>ExecutionMode == "baked-pack"</c>) from
/// <see cref="IGpProcessReleaseStore"/> into canonical <see cref="ProcessDefinition"/> entries
/// when <see cref="GpuPacksOptions.Enabled"/> is true and the host holds the
/// <see cref="FeatureCatalog.GpuGeoprocessingKey"/> entitlement.
/// </summary>
internal sealed class PackReleaseProcessCatalog(
    IGpProcessReleaseStore releaseStore,
    IOptionsMonitor<GpuPacksOptions> gpuPacksOptions,
    ILicenseEntitlementService? licenseService = null) : IProcessCatalog
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);

    private readonly object _refreshGate = new();
    private volatile CachedSnapshot _snapshot = new([], DateTimeOffset.MinValue);
    private int _refreshInFlight;

    private sealed record CachedSnapshot(
        IReadOnlyList<ActiveManagedPackRelease> Releases,
        DateTimeOffset LoadedAt);

    public bool IsEnabledAndEntitled()
    {
        if (!gpuPacksOptions.CurrentValue.Enabled)
        {
            return false;
        }

        if (licenseService is null)
        {
            return false;
        }

        return licenseService.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey).IsActive;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var bindings = await releaseStore.ListBindingsAsync(cancellationToken).ConfigureAwait(false);
        if (bindings.Count == 0)
        {
            _snapshot = new CachedSnapshot([], DateTimeOffset.UtcNow);
            return;
        }

        var releaseTasks = bindings
            .Select(binding => releaseStore.GetReleaseAsync(binding.LockDigest, cancellationToken))
            .ToArray();
        var releases = await Task.WhenAll(releaseTasks).ConfigureAwait(false);

        var results = new List<ActiveManagedPackRelease>(bindings.Count);
        for (var i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            var release = releases[i];
            if (release?.Lock.ManagedPack is not { } pack
                || !string.Equals(pack.ExecutionMode, GpReleaseManagedPack.BakedPackMode, StringComparison.Ordinal))
            {
                continue;
            }

            results.Add(new ActiveManagedPackRelease(binding, release, pack, ToProcessDefinition(binding, release.Lock, pack)));
        }

        _snapshot = new CachedSnapshot(results, DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<ProcessDefinition> ListProcesses()
    {
        if (!IsEnabledAndEntitled())
        {
            return [];
        }

        return ResolveActiveReleases().Select(static item => item.Definition).ToArray();
    }

    public IReadOnlyList<ProcessDefinition> GetProcessesByCategory(string category)
        => string.IsNullOrWhiteSpace(category)
            ? []
            : ListProcesses()
                .Where(p => string.Equals(p.Category, category, StringComparison.OrdinalIgnoreCase))
                .ToArray();

    public ProcessDefinition? GetProcess(string processId)
    {
        if (string.IsNullOrWhiteSpace(processId) || !IsEnabledAndEntitled())
        {
            return null;
        }

        return TryGetActiveRelease(processId, out var active) && active is not null ? active.Definition : null;
    }

    public bool TryGetActiveRelease(string processId, out ActiveManagedPackRelease? active)
    {
        active = null;
        if (string.IsNullOrWhiteSpace(processId) || !IsEnabledAndEntitled())
        {
            return false;
        }

        foreach (var candidate in ResolveActiveReleases())
        {
            if (string.Equals(candidate.Definition.ProcessId, processId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Binding.Process, processId, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(candidate.Pack.ProtocolMetadata?.GpServerTaskName)
                    && string.Equals(candidate.Pack.ProtocolMetadata.GpServerTaskName, processId, StringComparison.OrdinalIgnoreCase)))
            {
                active = candidate;
                return true;
            }
        }

        return false;
    }

    private IReadOnlyList<ActiveManagedPackRelease> ResolveActiveReleases()
    {
        // Fast non-blocking path for in-memory stores whose tasks complete synchronously:
        // zero thread-pool blocking and immediate visibility for tests/activations.
        var bindingsTask = releaseStore.ListBindingsAsync(CancellationToken.None);
        if (bindingsTask.IsCompletedSuccessfully)
        {
            var bindings = bindingsTask.Result;
            if (bindings.Count == 0)
            {
                _snapshot = new CachedSnapshot([], DateTimeOffset.UtcNow);
                return [];
            }

            var syncResults = new List<ActiveManagedPackRelease>(bindings.Count);
            var allSync = true;
            foreach (var binding in bindings)
            {
                var relTask = releaseStore.GetReleaseAsync(binding.LockDigest, CancellationToken.None);
                if (!relTask.IsCompletedSuccessfully)
                {
                    allSync = false;
                    break;
                }

                var release = relTask.Result;
                if (release?.Lock.ManagedPack is not { } pack
                    || !string.Equals(pack.ExecutionMode, GpReleaseManagedPack.BakedPackMode, StringComparison.Ordinal))
                {
                    continue;
                }

                syncResults.Add(new ActiveManagedPackRelease(binding, release, pack, ToProcessDefinition(binding, release.Lock, pack)));
            }

            if (allSync)
            {
                _snapshot = new CachedSnapshot(syncResults, DateTimeOffset.UtcNow);
                return syncResults;
            }
        }

        // Async-safe cached path for durable stores (never blocks request threads with sync-over-async).
        var cached = _snapshot;
        if (DateTimeOffset.UtcNow - cached.LoadedAt >= CacheTtl)
        {
            TriggerBackgroundRefresh();
        }

        return cached.Releases;
    }

    private void TriggerBackgroundRefresh()
    {
        if (Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Preserve last known-good snapshot on transient store failures.
            }
            finally
            {
                lock (_refreshGate)
                {
                    Volatile.Write(ref _refreshInFlight, 0);
                }
            }
        });
    }

    private static ProcessDefinition ToProcessDefinition(
        GpProcessBinding binding,
        GpProcessReleaseLock releaseLock,
        GpReleaseManagedPack pack)
    {
        var processId = !string.IsNullOrWhiteSpace(pack.ProtocolMetadata.OgcProcessId)
            ? pack.ProtocolMetadata.OgcProcessId!
            : binding.Process;

        var parameters = BuildParameters(binding.Process, processId, pack);
        var outputKinds = BuildOutputArtifactKinds(binding.Process, processId, pack);

        return new ProcessDefinition
        {
            ProcessId = processId,
            Title = pack.ProtocolMetadata.Title ?? releaseLock.Process.Name,
            Description = pack.ProtocolMetadata.Description ?? $"Release-pinned GPU pack ({releaseLock.Process.Version}).",
            Category = pack.ProtocolMetadata.Category ?? "imagery.geoai",
            RuntimeProfile = pack.RuntimeProfile,
            ExecutionKind = ProcessExecutionKind.Job,
            SupportedExecutionModes = ProcessExecutionModes.Async,
            SupportedEntryPoints = ProcessEntryPoints.Job | ProcessEntryPoints.Protocol | ProcessEntryPoints.Workflow,
            ConfigurationDependency = "batch.gpu_queue_arn",
            GPServerTaskName = pack.ProtocolMetadata.GpServerTaskName,
            Parameters = parameters,
            OutputArtifactKinds = outputKinds,
        };
    }

    private static ProcessParameterSpec[] BuildParameters(
        string bindingProcess,
        string processId,
        GpReleaseManagedPack pack)
    {
        if (pack.ProtocolMetadata.Parameters is { Count: > 0 } declared)
        {
            return declared.Select(static p => new ProcessParameterSpec
            {
                Name = p.Name,
                DisplayName = p.DisplayName ?? p.Name,
                Description = p.Description ?? string.Empty,
                ValueType = Enum.TryParse<ProcessParameterValueType>(p.ValueType, ignoreCase: true, out var vt)
                    ? vt
                    : ProcessParameterValueType.Text,
                Required = p.Required,
                DefaultValue = p.DefaultValue,
            }).ToArray();
        }

        // Legacy fallback strictly for wildfire burn-impact locks published before v2 parameter metadata.
        var isLegacyWildfire = bindingProcess.Contains("wildfire", StringComparison.OrdinalIgnoreCase)
            || processId.Contains("wildfire", StringComparison.OrdinalIgnoreCase);
        if (isLegacyWildfire)
        {
            return
            [
                new ProcessParameterSpec
                {
                    Name = "pre_stac_item_url",
                    DisplayName = "Pre-event STAC Item URL",
                    Description = "HTTPS URL of the pre-event STAC item from an allowlisted STAC host.",
                    ValueType = ProcessParameterValueType.Text,
                    Required = pack.AdmissionLimits.RequiredStacItemCount == 2,
                },
                new ProcessParameterSpec
                {
                    Name = "post_stac_item_url",
                    DisplayName = "Post-event STAC Item URL",
                    Description = "HTTPS URL of the post-event STAC item from an allowlisted STAC host.",
                    ValueType = ProcessParameterValueType.Text,
                    Required = pack.AdmissionLimits.RequiredStacItemCount == 2,
                },
                new ProcessParameterSpec
                {
                    Name = "aoi_geojson",
                    DisplayName = "Area of Interest (GeoJSON)",
                    Description = $"WGS84 GeoJSON polygon or bbox (max {pack.AdmissionLimits.MaxAoiAreaKm2:F0} km²).",
                    ValueType = ProcessParameterValueType.Text,
                    Required = true,
                },
                new ProcessParameterSpec
                {
                    Name = "target_parcels_layer",
                    DisplayName = "Target Parcels Layer",
                    Description = "Optional Honua parcel layer identifier for spatial impact join.",
                    ValueType = ProcessParameterValueType.LayerId,
                    Required = false,
                },
                new ProcessParameterSpec
                {
                    Name = "target_buildings_layer",
                    DisplayName = "Target Buildings Layer",
                    Description = "Optional Honua buildings layer identifier for structure impact join.",
                    ValueType = ProcessParameterValueType.LayerId,
                    Required = false,
                },
                new ProcessParameterSpec
                {
                    Name = "confidence_threshold",
                    DisplayName = "Confidence Threshold",
                    Description = "Burn severity confidence threshold (0.50 to 0.95).",
                    ValueType = ProcessParameterValueType.FloatingPoint,
                    Required = false,
                    DefaultValue = "0.70",
                },
            ];
        }

        // Generic non-wildfire pack without declared parameters: expose minimal bounded AOI input.
        return
        [
            new ProcessParameterSpec
            {
                Name = "aoi_geojson",
                DisplayName = "Area of Interest (GeoJSON)",
                Description = $"WGS84 GeoJSON polygon or bbox (max {pack.AdmissionLimits.MaxAoiAreaKm2:F0} km²).",
                ValueType = ProcessParameterValueType.Text,
                Required = false,
            },
        ];
    }

    private static ArtifactKind[] BuildOutputArtifactKinds(
        string bindingProcess,
        string processId,
        GpReleaseManagedPack pack)
    {
        if (pack.ProtocolMetadata.OutputArtifactKinds is { Count: > 0 } declared)
        {
            var parsed = declared
                .Select(static k => Enum.TryParse<ArtifactKind>(k, ignoreCase: true, out var kind) ? (ArtifactKind?)kind : null)
                .Where(static k => k.HasValue)
                .Select(static k => k!.Value)
                .ToArray();
            if (parsed.Length > 0)
            {
                return parsed;
            }
        }

        var isLegacyWildfire = bindingProcess.Contains("wildfire", StringComparison.OrdinalIgnoreCase)
            || processId.Contains("wildfire", StringComparison.OrdinalIgnoreCase);
        if (isLegacyWildfire)
        {
            return
            [
                ArtifactKind.FeatureLayer,
                ArtifactKind.FeatureLayer,
                ArtifactKind.FeatureLayer,
                ArtifactKind.Raster,
                ArtifactKind.Report,
                ArtifactKind.File,
            ];
        }

        return
        [
            ArtifactKind.Raster,
            ArtifactKind.FeatureLayer,
            ArtifactKind.Report,
            ArtifactKind.File,
        ];
    }
}

/// <summary>
/// Merges immutable built-in catalog processes with active release-pinned GPU packs.
/// Built-in process IDs always take precedence so a pack release can never shadow a built-in tool.
/// </summary>
internal sealed class CompositeProcessCatalog(
    BuiltInProcessCatalog builtIn,
    PackReleaseProcessCatalog packReleases) : IProcessCatalog
{
    public IReadOnlyList<ProcessDefinition> ListProcesses()
    {
        var baseProcesses = builtIn.ListProcesses();
        var packProcesses = packReleases.ListProcesses();
        if (packProcesses.Count == 0)
        {
            return baseProcesses;
        }

        var seen = new HashSet<string>(baseProcesses.Select(static p => p.ProcessId), StringComparer.OrdinalIgnoreCase);
        var merged = new List<ProcessDefinition>(baseProcesses.Count + packProcesses.Count);
        merged.AddRange(baseProcesses);
        foreach (var pack in packProcesses)
        {
            if (seen.Add(pack.ProcessId))
            {
                merged.Add(pack);
            }
        }

        return merged;
    }

    public ProcessDefinition? GetProcess(string processId)
        => builtIn.GetProcess(processId) ?? packReleases.GetProcess(processId);

    public IReadOnlyList<ProcessDefinition> GetProcessesByCategory(string category)
        => string.IsNullOrWhiteSpace(category)
            ? []
            : ListProcesses()
                .Where(p => string.Equals(p.Category, category, StringComparison.OrdinalIgnoreCase))
                .ToArray();
}

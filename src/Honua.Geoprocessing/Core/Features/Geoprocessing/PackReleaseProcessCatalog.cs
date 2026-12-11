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

    private List<ActiveManagedPackRelease> ResolveActiveReleases()
    {
        var bindings = releaseStore.ListBindingsAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (bindings.Count == 0)
        {
            return [];
        }

        var results = new List<ActiveManagedPackRelease>(bindings.Count);
        foreach (var binding in bindings)
        {
            var release = releaseStore.GetReleaseAsync(binding.LockDigest, CancellationToken.None).GetAwaiter().GetResult();
            if (release?.Lock.ManagedPack is not { } pack
                || !string.Equals(pack.ExecutionMode, GpReleaseManagedPack.BakedPackMode, StringComparison.Ordinal))
            {
                continue;
            }

            results.Add(new ActiveManagedPackRelease(binding, release, pack, ToProcessDefinition(binding, release.Lock, pack)));
        }

        return results;
    }

    private static ProcessDefinition ToProcessDefinition(
        GpProcessBinding binding,
        GpProcessReleaseLock releaseLock,
        GpReleaseManagedPack pack)
    {
        var processId = !string.IsNullOrWhiteSpace(pack.ProtocolMetadata.OgcProcessId)
            ? pack.ProtocolMetadata.OgcProcessId!
            : binding.Process;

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
            Parameters =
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
            ],
            OutputArtifactKinds =
            [
                ArtifactKind.FeatureLayer,
                ArtifactKind.FeatureLayer,
                ArtifactKind.FeatureLayer,
                ArtifactKind.Raster,
                ArtifactKind.Report,
                ArtifactKind.File,
            ],
        };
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

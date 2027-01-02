// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Shared.Services;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Geoprocessing.Release;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

internal sealed record ActiveManagedPackRelease(
    GpProcessBinding Binding,
    GpProcessReleaseRecord Release,
    GpReleaseManagedPack Pack,
    ProcessDefinition Definition);

internal sealed class PackReleaseProcessCatalog(
    IGpProcessReleaseStore releaseStore,
    IOptionsMonitor<GpuPacksOptions> gpuPacksOptions,
    ILicenseEntitlementService? licenseService = null) : IProcessCatalog
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(15);

    private readonly object _refreshGate = new();
    private volatile CachedSnapshot _snapshot = new([], DateTimeOffset.MinValue);
    private long _nextRetryAfterUtcTicks;
    private int _refreshInFlight;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal ILogger<PackReleaseProcessCatalog>? Logger { get; init; }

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
            _snapshot = new CachedSnapshot([], Clock.GetUtcNow());
            Interlocked.Exchange(ref _nextRetryAfterUtcTicks, 0);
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

        _snapshot = new CachedSnapshot(results, Clock.GetUtcNow());
        Interlocked.Exchange(ref _nextRetryAfterUtcTicks, 0);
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
        // Only explicit in-memory stores execute synchronously; durable stores must always
        // serve from the cached snapshot and refresh in the background after CacheTtl.
        if (releaseStore is InMemoryGpProcessReleaseStore)
        {
            return ResolveSynchronousReleases();
        }

        var cached = _snapshot;
        var now = Clock.GetUtcNow();
        if (now - cached.LoadedAt >= CacheTtl && now.UtcTicks >= Interlocked.Read(ref _nextRetryAfterUtcTicks))
        {
            TriggerBackgroundRefresh();
        }

        return cached.Releases;
    }

    private IReadOnlyList<ActiveManagedPackRelease> ResolveSynchronousReleases()
    {
        var bindingsPending = releaseStore.ListBindingsAsync(CancellationToken.None);
        if (!TryGetCompletedResult(bindingsPending, out var bindings))
        {
            return _snapshot.Releases;
        }

        if (bindings.Count == 0)
        {
            _snapshot = new CachedSnapshot([], Clock.GetUtcNow());
            return [];
        }

        var syncResults = new List<ActiveManagedPackRelease>(bindings.Count);
        foreach (var binding in bindings)
        {
            var releasePending = releaseStore.GetReleaseAsync(binding.LockDigest, CancellationToken.None);
            if (!TryGetCompletedResult(releasePending, out var release))
            {
                return _snapshot.Releases;
            }

            if (release?.Lock.ManagedPack is not { } pack
                || !string.Equals(pack.ExecutionMode, GpReleaseManagedPack.BakedPackMode, StringComparison.Ordinal))
            {
                continue;
            }

            syncResults.Add(new ActiveManagedPackRelease(binding, release, pack, ToProcessDefinition(binding, release.Lock, pack)));
        }

        _snapshot = new CachedSnapshot(syncResults, Clock.GetUtcNow());
        return syncResults;
    }

    private static bool TryGetCompletedResult<T>(Task<T> completed, out T value)
    {
        if (completed.IsCompletedSuccessfully)
        {
            value = completed.Result;
            return true;
        }

        value = default!;
        return false;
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
                Interlocked.Exchange(ref _nextRetryAfterUtcTicks, (Clock.GetUtcNow() + FailureRetryDelay).UtcTicks);
                PackReleaseProcessCatalogLog.RefreshFailed(Logger ?? NullLogger<PackReleaseProcessCatalog>.Instance, ex);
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
                ValueType = DefinedEnumParser.ParseOrNull<ProcessParameterValueType>(p.ValueType) ?? ProcessParameterValueType.Text,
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
                .Select(DefinedEnumParser.ParseOrNull<ArtifactKind>)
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

internal sealed class PackReleaseProcessCatalogWarmupService(
    PackReleaseProcessCatalog catalog,
    ILogger<PackReleaseProcessCatalogWarmupService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!catalog.IsEnabledAndEntitled())
        {
            return;
        }

        try
        {
            await catalog.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PackReleaseProcessCatalogLog.WarmupFailed(logger, ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static partial class PackReleaseProcessCatalogLog
{
    [LoggerMessage(
        EventId = 9921,
        Level = LogLevel.Warning,
        Message = "Failed to refresh GPU pack release catalog; preserving last known-good snapshot.")]
    public static partial void RefreshFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 9922,
        Level = LogLevel.Warning,
        Message = "Failed to warm up GPU pack release catalog during startup.")]
    public static partial void WarmupFailed(ILogger logger, Exception exception);
}

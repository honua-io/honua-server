// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Geoprocessing;

internal static class RasterGpuRoutingPolicy
{
    public const string ComputeTierParameterName = "computeTier";
    public const string ComputeTierAuto = "auto";
    public const string ComputeTierCpu = "cpu";
    public const string ComputeTierGpu = "gpu";

    public const string RoutingRuntimeParameterKey = "honua.routing.runtime";
    public const string RoutingReasonParameterKey = "honua.routing.reason";

    public const string ReasonRasterGpuDisabled = "raster-gpu-disabled";
    public const string ReasonGpuEntitlementMissing = "gpu-entitlement-missing";
    public const string ReasonAutoRoutingDisabled = "auto-routing-disabled";
    public const string ReasonProcessNotGpuEligible = "process-not-gpu-eligible";
    public const string ReasonGpuKernelNotImplemented = "gpu-kernel-not-implemented";
    public const string ReasonCallerCpuTier = "caller-cpu-tier";
    public const string ReasonCallerGpuTier = "caller-gpu-tier";
    public const string ReasonBelowPixelThreshold = "below-pixel-threshold";
    public const string ReasonAutoPixelEscalation = "auto-pixel-escalation";
    public const string ReasonGpuConcurrencyFallbackNative = "gpu-concurrency-fallback-native";
    public const string ReasonGpuContractVersionUnsupportedFallbackNative = "gpu-contract-version-unsupported-fallback-native";

    public static void ValidateEarlySyntax(
        AnalysisPlan plan,
        GpuPacksOptions options,
        bool isEntitled,
        IReadOnlyDictionary<string, string>? protocolMetadata)
    {
        ArgumentNullException.ThrowIfNull(plan);
        options ??= new GpuPacksOptions();

        AnalysisPlanStep? targetStep = null;
        foreach (var step in plan.Steps)
        {
            if (step.Kind != AnalysisPlanStepKind.Geoprocess)
            {
                continue;
            }

            RejectRawCallerSizingOverrides(step.Inputs);
            ValidateComputeTierInput(step);

            if (targetStep is null && !string.IsNullOrWhiteSpace(step.ProcessId))
            {
                targetStep = step;
            }
        }

        if (targetStep is null || string.IsNullOrWhiteSpace(targetStep.ProcessId))
        {
            return;
        }

        var tier = ResolveNormalizedComputeTier(targetStep);
        if (!string.Equals(tier, ComputeTierGpu, StringComparison.Ordinal))
        {
            return;
        }

        if (!IsEligible(targetStep.ProcessId))
        {
            throw new GeoprocessingValidationException(
                $"Process '{targetStep.ProcessId}' is not eligible for GPU raster execution; computeTier='gpu' is only supported on eligible raster and surface compute processes.");
        }

        if (protocolMetadata is not null)
        {
            RejectRawCallerSizingOverrides(protocolMetadata);
        }

        if (!options.Enabled || !options.RasterGpuEnabled)
        {
            throw new GeoprocessingValidationException(
                "GPU raster execution is disabled (requires Features:GpuPacks:Enabled and Features:GpuPacks:RasterGpuEnabled).");
        }

        if (!isEntitled)
        {
            throw new GeoprocessingValidationException(
                "Tenant is not entitled to GPU raster execution (requires gp.gpu-packs entitlement).");
        }

        if (!IsImplemented(targetStep.ProcessId))
        {
            throw new GeoprocessingValidationException(
                $"Process '{targetStep.ProcessId}' does not yet have an implemented GPU raster kernel; "
                + "currently implemented GPU raster operations are surface.hillshade, surface.viewshed, and raster.zonal-statistics.");
        }
    }

    public static readonly FrozenSet<string> ImplementedGpuRasterProcesses = new[]
    {
        "surface.hillshade",
        "surface.viewshed",
        "raster.zonal-statistics",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> Tier1ComputeHeavyProcesses = new[]
    {
        "surface.viewshed",
        "raster.interpolate-idw",
        "raster.interpolate-kriging",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> Tier2FocalMathZonalProcesses = new[]
    {
        "surface.slope",
        "surface.aspect",
        "surface.hillshade",
        "surface.rugosity-tri",
        "surface.rugosity-tpi",
        "surface.roughness",
        "raster.map-algebra",
        "raster.spectral-index",
        "raster.reclassify",
        "raster.zonal-statistics",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> GpuEligibleRasterProcesses =
        Tier1ComputeHeavyProcesses
            .Concat(Tier2FocalMathZonalProcesses)
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ForbiddenCallerSizingKeys = new[]
    {
        "resourceHints",
        "gpuCount",
        "timeoutSeconds",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsEligible(string? processId)
        => !string.IsNullOrWhiteSpace(processId) && GpuEligibleRasterProcesses.Contains(processId);

    public static bool IsImplemented(string? processId)
        => !string.IsNullOrWhiteSpace(processId) && ImplementedGpuRasterProcesses.Contains(processId);

    public static bool IsComputeHeavy(string? processId)
        => !string.IsNullOrWhiteSpace(processId) && Tier1ComputeHeavyProcesses.Contains(processId);

    // Whether the plan can still be routed to the GPU runtime once its raster sizes are known.
    public static bool MayRouteToGpu(AnalysisPlan plan, GpuPacksOptions options, bool isEntitled)
    {
        var target = plan.Steps.FirstOrDefault(static step =>
            step.Kind == AnalysisPlanStepKind.Geoprocess && !string.IsNullOrWhiteSpace(step.ProcessId));
        if (target is null || !options.Enabled || !options.RasterGpuEnabled || !isEntitled || !IsImplemented(target.ProcessId))
        {
            return false;
        }

        return ResolveNormalizedComputeTier(target) switch
        {
            ComputeTierGpu => true,
            ComputeTierCpu => false,
            _ => options.RasterGpuAutoRouting,
        };
    }

    public static bool IsRasterOrSurfacePlan(AnalysisPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        foreach (var step in plan.Steps)
        {
            if (step.Kind != AnalysisPlanStepKind.Geoprocess)
            {
                continue;
            }

            if (IsEligible(step.ProcessId)
                || (!string.IsNullOrWhiteSpace(step.ProcessId)
                    && (step.ProcessId.StartsWith("raster.", StringComparison.OrdinalIgnoreCase)
                        || step.ProcessId.StartsWith("surface.", StringComparison.OrdinalIgnoreCase)))
                || step.Inputs.ContainsKey(ComputeTierParameterName))
            {
                return true;
            }
        }

        return false;
    }

    public static (string SelectedRuntime, string RoutingReason, bool UsedGpuFallback) Evaluate(
        AnalysisPlan plan,
        GpuPacksOptions options,
        bool isEntitled,
        bool gpuSlotAvailable)
        => Evaluate(plan, options, isEntitled, gpuSlotAvailable, protocolMetadata: null, isAdminOverride: false);

    public static (string SelectedRuntime, string RoutingReason, bool UsedGpuFallback) Evaluate(
        AnalysisPlan plan,
        GpuPacksOptions options,
        bool isEntitled,
        bool gpuSlotAvailable,
        IReadOnlyDictionary<string, string>? protocolMetadata)
        => Evaluate(plan, options, isEntitled, gpuSlotAvailable, protocolMetadata, isAdminOverride: false);

    public static (string SelectedRuntime, string RoutingReason, bool UsedGpuFallback) Evaluate(
        AnalysisPlan plan,
        GpuPacksOptions options,
        bool isEntitled,
        bool gpuSlotAvailable,
        IReadOnlyDictionary<string, string>? protocolMetadata,
        bool isAdminOverride)
    {
        ArgumentNullException.ThrowIfNull(plan);
        options ??= new GpuPacksOptions();

        AnalysisPlanStep? targetStep = null;

        foreach (var step in plan.Steps)
        {
            if (step.Kind != AnalysisPlanStepKind.Geoprocess)
            {
                continue;
            }

            RejectRawCallerSizingOverrides(step.Inputs);
            ValidateComputeTierInput(step);

            if (targetStep is null && !string.IsNullOrWhiteSpace(step.ProcessId))
            {
                targetStep = step;
            }
        }

        if (targetStep is null || string.IsNullOrWhiteSpace(targetStep.ProcessId))
        {
            return (RuntimeProfiles.Native, ReasonProcessNotGpuEligible, false);
        }

        var tier = ResolveNormalizedComputeTier(targetStep);

        if (!IsEligible(targetStep.ProcessId))
        {
            if (string.Equals(tier, ComputeTierGpu, StringComparison.Ordinal))
            {
                throw new GeoprocessingValidationException(
                    $"Process '{targetStep.ProcessId}' is not eligible for GPU raster execution; computeTier='gpu' is only supported on eligible raster and surface compute processes.");
            }

            return (
                RuntimeProfiles.Native,
                string.Equals(tier, ComputeTierCpu, StringComparison.Ordinal)
                    ? ReasonCallerCpuTier
                    : ReasonProcessNotGpuEligible,
                false);
        }

        if (string.Equals(tier, ComputeTierCpu, StringComparison.Ordinal))
        {
            return (RuntimeProfiles.Native, ReasonCallerCpuTier, false);
        }

        if (string.Equals(tier, ComputeTierGpu, StringComparison.Ordinal))
        {
            if (protocolMetadata is not null)
            {
                RejectRawCallerSizingOverrides(protocolMetadata);
            }

            if (!options.Enabled || !options.RasterGpuEnabled)
            {
                throw new GeoprocessingValidationException(
                    "GPU raster execution is disabled (requires Features:GpuPacks:Enabled and Features:GpuPacks:RasterGpuEnabled).");
            }

            if (!isEntitled)
            {
                throw new GeoprocessingValidationException(
                    "Tenant is not entitled to GPU raster execution (requires gp.gpu-packs entitlement).");
            }

            if (!IsImplemented(targetStep.ProcessId))
            {
                throw new GeoprocessingValidationException(
                    $"Process '{targetStep.ProcessId}' does not yet have an implemented GPU raster kernel; "
                    + "currently implemented GPU raster operations are surface.hillshade, surface.viewshed, and raster.zonal-statistics.");
            }

            var explicitPixels = EstimatePixelCount(targetStep);
            var minExplicitPixels = Math.Max(1L, options.RasterGpuExplicitTierMinPixels);
            if (!isAdminOverride && explicitPixels < minExplicitPixels)
            {
                throw new GeoprocessingValidationException(
                    $"computeTier='gpu' requires server-verified raster dimensions of at least {minExplicitPixels:N0} pixels "
                    + $"(verified: {explicitPixels:N0}) unless submitted by an administrator.");
            }

            if (!gpuSlotAvailable && options.FallbackToNativeWhenGpuBusy)
            {
                return (RuntimeProfiles.Native, ReasonGpuConcurrencyFallbackNative, true);
            }

            return (RuntimeProfiles.GpuPack, ReasonCallerGpuTier, false);
        }

        // tier == "auto" (default)
        if (!options.Enabled || !options.RasterGpuEnabled)
        {
            return (RuntimeProfiles.Native, ReasonRasterGpuDisabled, false);
        }

        if (!isEntitled)
        {
            return (RuntimeProfiles.Native, ReasonGpuEntitlementMissing, false);
        }

        if (!options.RasterGpuAutoRouting)
        {
            return (RuntimeProfiles.Native, ReasonAutoRoutingDisabled, false);
        }

        if (!IsImplemented(targetStep.ProcessId))
        {
            return (RuntimeProfiles.Native, ReasonGpuKernelNotImplemented, false);
        }

        var estimatedPixels = EstimatePixelCount(targetStep);
        var threshold = ResolveAutoPixelThreshold(targetStep.ProcessId, options);

        if (estimatedPixels < threshold)
        {
            return (RuntimeProfiles.Native, ReasonBelowPixelThreshold, false);
        }

        if (protocolMetadata is not null)
        {
            RejectRawCallerSizingOverrides(protocolMetadata);
        }

        if (!gpuSlotAvailable && options.FallbackToNativeWhenGpuBusy)
        {
            return (RuntimeProfiles.Native, ReasonGpuConcurrencyFallbackNative, true);
        }

        return (RuntimeProfiles.GpuPack, ReasonAutoPixelEscalation, false);
    }

    internal static long ResolveAutoPixelThreshold(string processId, GpuPacksOptions options)
    {
        var computeHeavy = IsComputeHeavy(processId);
        if (options.RasterGpuWarmPoolAvailable)
        {
            return computeHeavy
                ? Math.Max(1L, options.RasterGpuComputeHeavyMinPixels)
                : Math.Max(1L, options.RasterGpuDefaultMinPixels);
        }

        return computeHeavy
            ? Math.Max(1L, options.RasterGpuColdSpotComputeHeavyMinPixels)
            : Math.Max(1L, options.RasterGpuColdSpotDefaultMinPixels);
    }

    internal static long EstimatePixelCount(AnalysisPlanStep step)
    {
        ArgumentNullException.ThrowIfNull(step);

        // Trust ONLY server-resolved / typed raster source descriptors with verified
        // DeclaredDimensions. Raw caller strings (estimatedPixels, pixelCount, width/height)
        // are untrusted and must never trigger GPU Spot boots.
        long descriptorPixels = 0;
        if (step.RasterSources is { Count: > 0 })
        {
            foreach (var source in step.RasterSources.Values)
            {
                var sourcePixels = EstimateDescriptorPixels(source);
                if (sourcePixels > 0)
                {
                    descriptorPixels = SaturatingAdd(descriptorPixels, sourcePixels);
                }
            }
        }

        return descriptorPixels;
    }

    private static long EstimateDescriptorPixels(RasterSourceDescriptor source)
    {
        var dimensions = source switch
        {
            ObjectStoreCogRasterSourceDescriptor cog => cog.DeclaredDimensions,
            StagedArtifactRasterSourceDescriptor staged => staged.DeclaredDimensions,
            _ => null,
        };

        if (dimensions is null)
        {
            return 0;
        }

        var width = source.Selection?.PixelWindow is { Width: > 0 } window ? window.Width : dimensions.Width;
        var height = source.Selection?.PixelWindow is { Height: > 0 } hWindow ? hWindow.Height : dimensions.Height;
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        var bands = source.Selection?.Bands is { Count: > 0 } selectedBands
            ? selectedBands.Count
            : Math.Max(1, dimensions.BandCount);

        return SaturatingMultiply(SaturatingMultiply(width, height), bands);
    }

    private static void ValidateComputeTierInput(AnalysisPlanStep step)
    {
        if (!step.Inputs.TryGetValue(ComputeTierParameterName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var normalized = raw.Trim().ToLowerInvariant();
        if (normalized is not (ComputeTierAuto or ComputeTierCpu or ComputeTierGpu))
        {
            throw new GeoprocessingValidationException(
                $"Invalid computeTier '{raw.Trim()}' for process '{step.ProcessId}'. Allowed values are: auto, cpu, gpu.");
        }
    }

    private static string ResolveNormalizedComputeTier(AnalysisPlanStep step)
    {
        if (!step.Inputs.TryGetValue(ComputeTierParameterName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return ComputeTierAuto;
        }

        return raw.Trim().ToLowerInvariant();
    }

    private static void RejectRawCallerSizingOverrides(IReadOnlyDictionary<string, string> bag)
    {
        foreach (var key in bag.Keys)
        {
            if (ForbiddenCallerSizingKeys.Contains(key)
                || key.StartsWith("gp.resource.", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("batch.", StringComparison.OrdinalIgnoreCase))
            {
                throw new GeoprocessingValidationException(
                    $"Parameter '{key}' is not permitted; raw caller compute sizing is forbidden. Use bounded computeTier ('auto', 'cpu', or 'gpu') instead.");
            }
        }
    }

    private static long SaturatingMultiply(long a, long b)
    {
        if (a <= 0 || b <= 0)
        {
            return 0;
        }

        return a > long.MaxValue / b ? long.MaxValue : a * b;
    }

    private static long SaturatingAdd(long a, long b)
        => a > long.MaxValue - b ? long.MaxValue : a + b;
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;

namespace Honua.Core.Configuration;

/// <summary>
/// Operator configuration and safety ceilings for release-pinned GPU geoprocessing packs
/// (for example NVIDIA GeoNeMo packs running on scale-to-zero Managed EC2 GPU Batch).
/// Disabled by default (<see cref="Enabled"/> = false) so existing deployments are unchanged.
/// </summary>
public sealed class GpuPacksOptions
{
    public const string SectionName = "Features:GpuPacks";

    public bool Enabled { get; set; }

    /// <summary>
    /// Strict operator allowlist of HTTPS hostnames permitted for STAC search and worker STAC/COG fetches.
    /// Empty fails closed (denies all external STAC fetches).
    /// </summary>
    public string[] AllowedStacHosts { get; set; } = [];

    /// <summary>
    /// Default hard ceiling on Area of Interest (AOI) geodetic area in square kilometers
    /// when a pack release lock does not specify a tighter bound.
    /// </summary>
    [Range(1.0, 50_000.0)]
    public double DefaultMaxAoiAreaKm2 { get; set; } = 500.0;

    /// <summary>
    /// Default hard ceiling on estimated inference tiles per GPU job.
    /// </summary>
    [Range(1, 10_000)]
    public int DefaultMaxEstimatedTiles { get; set; } = 256;

    /// <summary>
    /// MCP-only confirmation threshold (estimated GPU-minutes). Above this value,
    /// <c>honua_start_process</c> requires explicit heavy-operation confirmation before dispatch.
    /// </summary>
    [Range(0.1, 240.0)]
    public double McpConfirmationThresholdGpuMinutes { get; set; } = 5.0;

    /// <summary>
    /// Enables optional server-governed GPU routing for eligible built-in raster and surface
    /// geoprocessing jobs. Disabled by default so existing deployments stay on native CPU.
    /// </summary>
    public bool RasterGpuEnabled { get; set; }

    /// <summary>
    /// When <see cref="RasterGpuEnabled"/> is true, automatically escalates eligible raster/surface
    /// jobs whose estimated pixel count meets the process break-even threshold from native CPU to
    /// <c>gpu-nvidia</c> when <c>computeTier</c> is omitted or <c>"auto"</c>.
    /// </summary>
    public bool RasterGpuAutoRouting { get; set; } = true;

    /// <summary>
    /// Default break-even pixel count threshold for Tier 2 focal, math, and zonal raster/surface
    /// processes (for example <c>surface.hillshade</c> and <c>raster.zonal-statistics</c>).
    /// </summary>
    [Range(1, long.MaxValue)]
    public long RasterGpuDefaultMinPixels { get; set; } = 100_000_000;

    /// <summary>
    /// Break-even pixel count threshold for Tier 1 compute-heavy processes
    /// (<c>surface.viewshed</c>, <c>raster.interpolate-idw</c>, <c>raster.interpolate-kriging</c>).
    /// </summary>
    [Range(1, long.MaxValue)]
    public long RasterGpuComputeHeavyMinPixels { get; set; } = 10_000_000;

    /// <summary>
    /// When a raster/surface job is routed to GPU but no tenant/global GPU concurrency slot is
    /// available, falls back cleanly to <c>native</c> CPU rather than failing admission.
    /// </summary>
    public bool FallbackToNativeWhenGpuBusy { get; set; } = true;
}

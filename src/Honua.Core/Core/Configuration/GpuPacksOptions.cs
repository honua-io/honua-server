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
    /// Indicates whether a warm GPU compute pool is provisioned (zero cold-start wait).
    /// Defaults to <c>false</c> for scale-to-zero Spot deployments, where higher cold-start
    /// pixel thresholds apply so small rasters never incur multi-minute EC2 boot latency.
    /// </summary>
    public bool RasterGpuWarmPoolAvailable { get; set; }

    /// <summary>
    /// Warm-pool break-even pixel count threshold for Tier 2 focal, math, and zonal raster/surface
    /// processes (for example <c>surface.hillshade</c> and <c>raster.zonal-statistics</c>).
    /// </summary>
    [Range(1, long.MaxValue)]
    public long RasterGpuDefaultMinPixels { get; set; } = 100_000_000;

    /// <summary>
    /// Warm-pool break-even pixel count threshold for Tier 1 compute-heavy processes
    /// (<c>surface.viewshed</c>, <c>raster.interpolate-idw</c>, <c>raster.interpolate-kriging</c>).
    /// </summary>
    [Range(1, long.MaxValue)]
    public long RasterGpuComputeHeavyMinPixels { get; set; } = 10_000_000;

    /// <summary>
    /// Cold-start Spot break-even pixel count threshold for Tier 1 compute-heavy processes
    /// when <see cref="RasterGpuWarmPoolAvailable"/> is <c>false</c> (empirical Tesla T4 Spot break-even).
    /// </summary>
    [Range(1, long.MaxValue)]
    public long RasterGpuColdSpotComputeHeavyMinPixels { get; set; } = 300_000_000;

    /// <summary>
    /// Cold-start Spot break-even pixel count threshold for Tier 2 focal, math, and zonal processes
    /// when <see cref="RasterGpuWarmPoolAvailable"/> is <c>false</c> (empirical Tesla T4 Spot break-even).
    /// </summary>
    [Range(1, long.MaxValue)]
    public long RasterGpuColdSpotDefaultMinPixels { get; set; } = 4_000_000_000;

    /// <summary>
    /// Server-verified minimum pixel floor required for non-admin callers requesting
    /// <c>computeTier="gpu"</c>, preventing GPU Spot boot waste on tiny inputs.
    /// </summary>
    [Range(1, long.MaxValue)]
    public long RasterGpuExplicitTierMinPixels { get; set; } = 1_000_000;

    /// <summary>
    /// Hard upper bound (seconds) applied to GPU-escalated built-in raster and surface jobs.
    /// </summary>
    [Range(60, 7200)]
    public int RasterGpuMaxTimeoutSeconds { get; set; } = 1800;

    /// <summary>
    /// Optional explicit catalog mapping of STAC catalog identifiers to full HTTPS search URLs
    /// (for example <c>{"earth-search": "https://earth-search.aws.element84.com/v1/search"}</c>).
    /// Every URL host is still enforced against <see cref="AllowedStacHosts"/>.
    /// </summary>
    public Dictionary<string, string> StacCatalogEndpoints { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When a raster/surface job is routed to GPU but no tenant/global GPU concurrency slot is
    /// available, falls back cleanly to <c>native</c> CPU rather than failing admission.
    /// </summary>
    public bool FallbackToNativeWhenGpuBusy { get; set; } = true;
}

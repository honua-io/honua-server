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
}

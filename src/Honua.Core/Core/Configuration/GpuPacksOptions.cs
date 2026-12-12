// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;

namespace Honua.Core.Configuration;

public sealed class GpuPacksOptions
{
    public const string SectionName = "Features:GpuPacks";

    public bool Enabled { get; set; }

    public string[] AllowedStacHosts { get; set; } = [];

    [Range(1.0, 50_000.0)]
    public double DefaultMaxAoiAreaKm2 { get; set; } = 500.0;

    [Range(1, 10_000)]
    public int DefaultMaxEstimatedTiles { get; set; } = 256;

    [Range(0.1, 240.0)]
    public double McpConfirmationThresholdGpuMinutes { get; set; } = 5.0;

    public bool RasterGpuEnabled { get; set; }

    public bool RasterGpuAutoRouting { get; set; } = true;

    public bool RasterGpuWarmPoolAvailable { get; set; }

    [Range(1, long.MaxValue)]
    public long RasterGpuDefaultMinPixels { get; set; } = 100_000_000;

    [Range(1, long.MaxValue)]
    public long RasterGpuComputeHeavyMinPixels { get; set; } = 10_000_000;

    [Range(1, long.MaxValue)]
    public long RasterGpuColdSpotComputeHeavyMinPixels { get; set; } = 300_000_000;

    [Range(1, long.MaxValue)]
    public long RasterGpuColdSpotDefaultMinPixels { get; set; } = 4_000_000_000;

    [Range(1, long.MaxValue)]
    public long RasterGpuExplicitTierMinPixels { get; set; } = 1_000_000;

    [Range(60, 7200)]
    public int RasterGpuMaxTimeoutSeconds { get; set; } = 1800;

    public Dictionary<string, string> StacCatalogEndpoints { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool FallbackToNativeWhenGpuBusy { get; set; } = true;
}

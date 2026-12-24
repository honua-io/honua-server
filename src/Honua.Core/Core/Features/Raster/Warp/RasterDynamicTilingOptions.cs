// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Warp;

public sealed class RasterDynamicTilingOptions
{
    public const string SectionName = "Raster:DynamicTiling";

    private const long MinimumBytes = 1024L * 1024L;
    private const long MaximumBytes = 1024L * 1024L * 1024L;

    public int MaxSourceTilesPerOutputTile { get; set; } = RasterWarpPlanner.DefaultMaxSourceTiles;

    public long MaxCompressedBytesPerOutputTile { get; set; } = 32L * 1024L * 1024L;

    public long MaxDecodedBytesPerOutputTile { get; set; } = 64L * 1024L * 1024L;

    public void Validate(ICollection<string> failures)
    {
        ArgumentNullException.ThrowIfNull(failures);
        if (MaxSourceTilesPerOutputTile is < 1 or > 64)
        {
            failures.Add($"{SectionName}:{nameof(MaxSourceTilesPerOutputTile)} must be between 1 and 64.");
        }

        ValidateBytes(MaxCompressedBytesPerOutputTile, nameof(MaxCompressedBytesPerOutputTile), failures);
        ValidateBytes(MaxDecodedBytesPerOutputTile, nameof(MaxDecodedBytesPerOutputTile), failures);
    }

    private static void ValidateBytes(long value, string name, ICollection<string> failures)
    {
        if (value is < MinimumBytes or > MaximumBytes)
        {
            failures.Add($"{SectionName}:{name} must be between {MinimumBytes} and {MaximumBytes} bytes.");
        }
    }
}

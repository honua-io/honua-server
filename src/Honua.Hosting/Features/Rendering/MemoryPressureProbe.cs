// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Rendering;

internal readonly record struct MemoryPressureSnapshot(
    long MemoryLoadBytes,
    long TotalAvailableMemoryBytes)
{
    internal bool HasMemoryLimit => TotalAvailableMemoryBytes > 0;

    internal double LoadRatio =>
        TotalAvailableMemoryBytes > 0
            ? Math.Clamp((double)MemoryLoadBytes / TotalAvailableMemoryBytes, 0d, 1d)
            : 0d;
}

internal interface IMemoryPressureProbe
{
    MemoryPressureSnapshot Sample();
}

internal sealed class GcMemoryPressureProbe : IMemoryPressureProbe
{
    public MemoryPressureSnapshot Sample()
    {
        var info = GC.GetGCMemoryInfo();
        return new MemoryPressureSnapshot(
            info.MemoryLoadBytes,
            info.TotalAvailableMemoryBytes);
    }
}

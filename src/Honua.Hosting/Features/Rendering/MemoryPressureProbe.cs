// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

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
    private const long UnlimitedCgroupThresholdBytes = 1L << 60;
    private static readonly TimeSpan DefaultSampleInterval = TimeSpan.FromMilliseconds(25);

    private readonly string _cgroupRoot;
    private readonly TimeSpan _sampleInterval;
    private readonly TimeProvider _timeProvider;
    private readonly object _cacheLock = new();
    private DateTimeOffset _lastSampledAt = DateTimeOffset.MinValue;
    private MemoryPressureSnapshot _cachedSnapshot;

    public GcMemoryPressureProbe()
        : this("/sys/fs/cgroup", DefaultSampleInterval, TimeProvider.System)
    {
    }

    internal GcMemoryPressureProbe(
        string cgroupRoot,
        TimeSpan sampleInterval,
        TimeProvider? timeProvider = null)
    {
        _cgroupRoot = cgroupRoot ?? throw new ArgumentNullException(nameof(cgroupRoot));
        _sampleInterval = sampleInterval < TimeSpan.Zero ? TimeSpan.Zero : sampleInterval;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public MemoryPressureSnapshot Sample()
    {
        if (_sampleInterval == TimeSpan.Zero)
        {
            return SampleLive();
        }

        var now = _timeProvider.GetUtcNow();
        lock (_cacheLock)
        {
            if (_lastSampledAt != DateTimeOffset.MinValue && (now - _lastSampledAt) < _sampleInterval)
            {
                return _cachedSnapshot;
            }

            _cachedSnapshot = SampleLive();
            _lastSampledAt = now;
            return _cachedSnapshot;
        }
    }

    private MemoryPressureSnapshot SampleLive()
    {
        if (TryReadCgroupV2(_cgroupRoot, out var cgroupV2))
        {
            return cgroupV2;
        }

        if (TryReadCgroupV1(_cgroupRoot, out var cgroupV1))
        {
            return cgroupV1;
        }

        return SampleProcessFallback();
    }

    private static MemoryPressureSnapshot SampleProcessFallback()
    {
        var gcInfo = GC.GetGCMemoryInfo();
        var workingSet = Environment.WorkingSet;
        var currentLoad = workingSet > 0 ? workingSet : gcInfo.MemoryLoadBytes;
        return new MemoryPressureSnapshot(currentLoad, gcInfo.TotalAvailableMemoryBytes);
    }

    private static bool TryReadCgroupV2(string root, out MemoryPressureSnapshot snapshot)
    {
        snapshot = default;
        if (!TryReadLimitFile(Path.Combine(root, "memory.max"), out var limitBytes)
            || !TryReadBytesFile(Path.Combine(root, "memory.current"), out var currentBytes))
        {
            return false;
        }

        var inactiveFile = ReadStatValue(Path.Combine(root, "memory.stat"), "inactive_file");
        var workingSet = Math.Max(0L, currentBytes - inactiveFile);
        snapshot = new MemoryPressureSnapshot(workingSet, limitBytes);
        return true;
    }

    private static bool TryReadCgroupV1(string root, out MemoryPressureSnapshot snapshot)
    {
        snapshot = default;
        var memoryRoot = Path.Combine(root, "memory");
        if (!TryReadLimitFile(Path.Combine(memoryRoot, "memory.limit_in_bytes"), out var limitBytes)
            || !TryReadBytesFile(Path.Combine(memoryRoot, "memory.usage_in_bytes"), out var usageBytes))
        {
            return false;
        }

        var statPath = Path.Combine(memoryRoot, "memory.stat");
        var inactiveFile = ReadStatValue(statPath, "total_inactive_file");
        if (inactiveFile <= 0)
        {
            inactiveFile = ReadStatValue(statPath, "inactive_file");
        }

        var workingSet = Math.Max(0L, usageBytes - inactiveFile);
        snapshot = new MemoryPressureSnapshot(workingSet, limitBytes);
        return true;
    }

    private static bool TryReadLimitFile(string path, out long limitBytes)
    {
        limitBytes = 0;
        if (!TryReadBytesFile(path, out var parsed) || parsed <= 0 || parsed >= UnlimitedCgroupThresholdBytes)
        {
            return false;
        }

        limitBytes = parsed;
        return true;
    }

    private static bool TryReadBytesFile(string path, out long value)
    {
        value = 0;
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var raw = File.ReadAllText(path).Trim();
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long ReadStatValue(string path, string key)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (TryParseStatLine(line, key, out var value))
                {
                    return value;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return 0;
    }

    private static bool TryParseStatLine(string line, string key, out long value)
    {
        value = 0;
        var span = line.AsSpan().Trim();
        if (!span.StartsWith(key, StringComparison.Ordinal) || span.Length <= key.Length || span[key.Length] != ' ')
        {
            return false;
        }

        var numberSpan = span[(key.Length + 1)..].Trim();
        return long.TryParse(numberSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= 0;
    }
}

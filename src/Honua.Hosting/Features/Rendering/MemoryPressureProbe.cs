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
        => ReadCgroupV2(_cgroupRoot)
            ?? ReadCgroupV1(_cgroupRoot)
            ?? SampleProcessFallback();

    private static MemoryPressureSnapshot SampleProcessFallback()
    {
        var gcInfo = GC.GetGCMemoryInfo();
        var workingSet = Environment.WorkingSet;
        var currentLoad = workingSet > 0 ? workingSet : gcInfo.MemoryLoadBytes;
        return new MemoryPressureSnapshot(currentLoad, gcInfo.TotalAvailableMemoryBytes);
    }

    private static MemoryPressureSnapshot? ReadCgroupV2(string root)
    {
        var limitBytes = ReadLimitFile(Path.Join(root, "memory.max"));
        var currentBytes = ReadBytesFile(Path.Join(root, "memory.current"));
        if (limitBytes is null || currentBytes is null)
        {
            return null;
        }

        var inactiveFile = ReadStatValue(Path.Join(root, "memory.stat"), "inactive_file");
        var workingSet = Math.Max(0L, currentBytes.Value - inactiveFile);
        return new MemoryPressureSnapshot(workingSet, limitBytes.Value);
    }

    private static MemoryPressureSnapshot? ReadCgroupV1(string root)
    {
        var memoryRoot = Path.Join(root, "memory");
        var limitBytes = ReadLimitFile(Path.Join(memoryRoot, "memory.limit_in_bytes"));
        var usageBytes = ReadBytesFile(Path.Join(memoryRoot, "memory.usage_in_bytes"));
        if (limitBytes is null || usageBytes is null)
        {
            return null;
        }

        var statPath = Path.Join(memoryRoot, "memory.stat");
        var inactiveFile = ReadStatValue(statPath, "total_inactive_file");
        if (inactiveFile <= 0)
        {
            inactiveFile = ReadStatValue(statPath, "inactive_file");
        }

        var workingSet = Math.Max(0L, usageBytes.Value - inactiveFile);
        return new MemoryPressureSnapshot(workingSet, limitBytes.Value);
    }

    private static long? ReadLimitFile(string path)
        => ReadBytesFile(path) is { } parsed && parsed > 0 && parsed < UnlimitedCgroupThresholdBytes
            ? parsed
            : null;

    private static long? ReadBytesFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var raw = File.ReadAllText(path).Trim();
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
                ? value
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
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
                if (ParseStatLine(line, key) is { } value)
                {
                    return value;
                }
            }
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }

        return 0;
    }

    private static long? ParseStatLine(string line, string key)
    {
        var span = line.AsSpan().Trim();
        if (!span.StartsWith(key, StringComparison.Ordinal) || span.Length <= key.Length || span[key.Length] != ' ')
        {
            return null;
        }

        var numberSpan = span[(key.Length + 1)..].Trim();
        return long.TryParse(numberSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value
            : null;
    }
}

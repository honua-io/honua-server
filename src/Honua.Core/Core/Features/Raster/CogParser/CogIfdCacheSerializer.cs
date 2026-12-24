// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.CogParser;

public sealed record CogPersistedIfdCache
{
    public const int CurrentVersion = 2;

    public int Version { get; init; } = CurrentVersion;

    public required string ETag { get; init; }

    public required long ObjectSizeBytes { get; init; }

    public required CogPersistedOverviewLevel[] OverviewLevels { get; init; }
}

public sealed record CogPersistedOverviewLevel
{
    public required int Level { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public required long IfdOffset { get; init; }

    public required long[] TileOffsets { get; init; }

    public required int[] TileByteCounts { get; init; }

    public byte[]? JpegTables { get; init; }

    public int Predictor { get; init; }

    public int TileWidth { get; init; }

    public int TileHeight { get; init; }

    public string? Compression { get; init; }

    public CogLevelMask? Mask { get; init; }
}

public static class CogIfdCacheSerializer
{
    public static byte[] Serialize(string etag, long objectSizeBytes, CogOverviewLevel[] overviewLevels)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(etag);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(objectSizeBytes);
        ArgumentNullException.ThrowIfNull(overviewLevels);

        var persistedLevels = new CogPersistedOverviewLevel[overviewLevels.Length];
        for (var i = 0; i < overviewLevels.Length; i++)
        {
            var level = overviewLevels[i];
            persistedLevels[i] = new CogPersistedOverviewLevel
            {
                Level = level.Level,
                Width = level.Width,
                Height = level.Height,
                IfdOffset = level.IfdOffset,
                TileOffsets = level.TileOffsets,
                TileByteCounts = level.TileByteCounts,
                JpegTables = level.JpegTables,
                Predictor = level.Predictor,
                TileWidth = level.TileWidth,
                TileHeight = level.TileHeight,
                Compression = level.Compression,
                Mask = level.Mask
            };
        }

        var payload = new CogPersistedIfdCache
        {
            Version = CogPersistedIfdCache.CurrentVersion,
            ETag = etag,
            ObjectSizeBytes = objectSizeBytes,
            OverviewLevels = persistedLevels
        };

        return JsonSerializer.SerializeToUtf8Bytes(payload, CogIfdCacheJsonContext.Default.CogPersistedIfdCache);
    }

    public static CogPersistedIfdCache? DeserializeOrNull(byte[]? data)
    {
        if (data is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(data, CogIfdCacheJsonContext.Default.CogPersistedIfdCache);
            return IsValid(parsed) ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static CogOverviewLevel[] ToOverviewLevels(CogPersistedIfdCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);

        var levels = new CogOverviewLevel[cache.OverviewLevels.Length];
        for (var i = 0; i < cache.OverviewLevels.Length; i++)
        {
            var persisted = cache.OverviewLevels[i];
            levels[i] = new CogOverviewLevel(
                persisted.Level,
                persisted.Width,
                persisted.Height,
                persisted.IfdOffset,
                persisted.TileOffsets,
                persisted.TileByteCounts,
                persisted.JpegTables,
                persisted.Predictor)
            {
                TileWidth = persisted.TileWidth,
                TileHeight = persisted.TileHeight,
                Compression = persisted.Compression,
                Mask = persisted.Mask,
            };
        }

        return levels;
    }

    private static bool IsValid(CogPersistedIfdCache? cache)
    {
        if (cache is null
            || cache.Version != CogPersistedIfdCache.CurrentVersion
            || string.IsNullOrWhiteSpace(cache.ETag)
            || cache.ObjectSizeBytes <= 0
            || cache.OverviewLevels is not { Length: > 0 })
        {
            return false;
        }

        foreach (var level in cache.OverviewLevels)
        {
            if (level is null
                || level.Width <= 0
                || level.Height <= 0
                || level.TileOffsets is null
                || level.TileByteCounts is null
                || level.TileOffsets.Length != level.TileByteCounts.Length
                || level.TileOffsets.Length == 0)
            {
                return false;
            }
        }

        return true;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CogPersistedIfdCache))]
[JsonSerializable(typeof(CogPersistedOverviewLevel))]
[JsonSerializable(typeof(CogPersistedOverviewLevel[]))]
internal sealed partial class CogIfdCacheJsonContext : JsonSerializerContext
{
}

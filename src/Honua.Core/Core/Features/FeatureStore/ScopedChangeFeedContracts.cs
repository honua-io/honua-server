// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore;

public readonly record struct ScopedChangeFeedBounds
{
    public required double MinX { get; init; }
    public required double MinY { get; init; }
    public required double MaxX { get; init; }
    public required double MaxY { get; init; }

    public bool IsValid()
        => double.IsFinite(MinX)
           && double.IsFinite(MinY)
           && double.IsFinite(MaxX)
           && double.IsFinite(MaxY)
           && MinX <= MaxX
           && MinY <= MaxY;
}

public readonly record struct ScopedChangeFeedCursor(
    long AfterGeneration,
    long AfterObjectId,
    long? PinnedThroughGeneration = null)
{
    private const string Prefix = "v1";

    public string Format()
    {
        var pinned = PinnedThroughGeneration?.ToString(CultureInfo.InvariantCulture) ?? "-";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Prefix}:{AfterGeneration}:{AfterObjectId}:{pinned}");
    }

    public static ScopedChangeFeedCursor? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = raw.Split(':');
        if (parts.Length != 4 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var afterGen)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var afterObjId))
        {
            return null;
        }

        long? pinned = null;
        if (!string.Equals(parts[3], "-", StringComparison.Ordinal))
        {
            if (!long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPinned)
                || parsedPinned < afterGen)
            {
                return null;
            }

            pinned = parsedPinned;
        }

        return new ScopedChangeFeedCursor(afterGen, afterObjId, pinned);
    }
}

public sealed record ScopedChangeFeedOptions(
    long RetentionGenerations = 10_000,
    int DefaultPageSize = 100,
    int MaxPageSize = 1_000);

public enum ScopedChangeKind
{
    Upsert,
    Tombstone
}

public enum ScopedTombstoneReason
{
    Deleted,
    LeftAreaScope,
    PermissionRevoked
}

public enum ScopedChangeFeedStatus
{
    Ok,
    ResyncRequired,
    AccessDenied
}

public sealed record ScopedChangeEntry
{
    public required long ObjectId { get; init; }

    public required long Generation { get; init; }

    public required ScopedChangeKind Kind { get; init; }

    public ScopedTombstoneReason? TombstoneReason { get; init; }

    public Feature? Feature { get; init; }

    public static ScopedChangeEntry Upsert(long generation, Feature feature)
        => new()
        {
            ObjectId = feature.Id,
            Generation = generation,
            Kind = ScopedChangeKind.Upsert,
            Feature = feature
        };

    public static ScopedChangeEntry Tombstone(long objectId, long generation, ScopedTombstoneReason reason)
        => new()
        {
            ObjectId = objectId,
            Generation = generation,
            Kind = ScopedChangeKind.Tombstone,
            TombstoneReason = reason,
            Feature = null
        };
}

public sealed record ScopedChangeFeedRequest
{
    public required int LayerId { get; init; }

    public ScopedChangeFeedBounds? AreaScope { get; init; }

    public string? Cursor { get; init; }

    public int? PageSize { get; init; }
}

public sealed record ScopedChangeFeedResponse
{
    public required ScopedChangeFeedStatus Status { get; init; }

    public required IReadOnlyList<ScopedChangeEntry> Entries { get; init; }

    public string? NextCursor { get; init; }

    public bool HasMore { get; init; }

    public long ThroughGeneration { get; init; }

    public long ResyncFloorGeneration { get; init; }
}

public interface IScopedChangeAccessEvaluator
{
    [RequiresPublishedLayerScope]
    ValueTask<bool> CanReadLayerAsync(int layerId, CancellationToken cancellationToken);

    bool CanReadFeature(Feature feature);
}

public interface IScopedChangeFeatureSource
{
    [RequiresPublishedLayerScope]
    ValueTask<Feature?> GetCurrentFeatureAsync(int layerId, long objectId, CancellationToken cancellationToken);

    bool IsWithinBounds(Feature feature, ScopedChangeFeedBounds bounds);
}

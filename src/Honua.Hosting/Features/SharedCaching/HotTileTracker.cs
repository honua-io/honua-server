// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.SharedCaching;

internal readonly record struct HotTileObservation(
    string PathAndQuery,
    SharedCacheSubject? Subject,
    IReadOnlyList<string> CacheTags);

internal sealed record HotTileQuery
{
    public string? ServiceId { get; init; }

    public string? LayerId { get; init; }

    public IReadOnlyCollection<string>? PurgeTargets { get; init; }

    public int MaxResults { get; init; } = SharedCacheWarmingOptions.DefaultMaxTilesPerWarm;
}

internal sealed record HotTileEntrySnapshot
{
    public required string PathAndQuery { get; init; }

    public string? ServiceId { get; init; }

    public string? LayerId { get; init; }

    public required long HitCount { get; init; }

    public required DateTimeOffset LastRequestedAt { get; init; }
}

internal sealed record HotTileTrackerSnapshot
{
    public required int TrackedCount { get; init; }

    public required int MaxTrackedTiles { get; init; }

    public required long TotalRecordedRequests { get; init; }

    public required IReadOnlyList<HotTileEntrySnapshot> TopTiles { get; init; }
}

// Bounded, anonymous-only tracker of the most requested tile URLs for post-purge warming.
internal sealed class HotTileTracker(
    IOptionsMonitor<SharedCacheOptions>? options = null,
    TimeProvider? timeProvider = null)
{
    internal const string WarmRequestHeader = "X-Honua-Cache-Warm";

    private const int MaxPathLength = 512;
    private static readonly FrozenSet<string> AllowedQueryParameters =
        new[] { "style", "f", "format" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TrackedTile> _entries = new(StringComparer.Ordinal);
    private long _totalRecordedRequests;

    internal void RecordHttpRequest(HttpContext context)
    {
        if (!ShouldTrackRequest(context))
        {
            return;
        }

        var pathAndQuery = BuildPathAndQuery(context.Request);
        if (pathAndQuery is null)
        {
            return;
        }

        var subject = SharedCacheResponse.Subject(context);
        var tags = CollectResponseTags(context, subject);
        Record(new HotTileObservation(pathAndQuery, subject, tags));
    }

    internal void Record(HotTileObservation observation)
    {
        if (!IsValidRelativeTilePath(observation.PathAndQuery))
        {
            return;
        }

        var warming = CurrentWarmingOptions();
        var now = _clock.GetUtcNow();
        var cutoff = now - warming.EffectiveWindow;

        lock (_gate)
        {
            _totalRecordedRequests++;
            if (_entries.TryGetValue(observation.PathAndQuery, out var existing))
            {
                if (existing.LastRequestedAt < cutoff)
                {
                    existing.HitCount = 0;
                }

                existing.HitCount++;
                existing.LastRequestedAt = now;
                existing.UpdateMetadata(observation.Subject, observation.CacheTags);
                return;
            }

            EnsureCapacityLocked(warming.EffectiveMaxTrackedTiles, cutoff);
            _entries[observation.PathAndQuery] = new TrackedTile(observation, now);
        }
    }

    internal IReadOnlyList<HotTileEntrySnapshot> SelectHotTiles(HotTileQuery query)
    {
        var warming = CurrentWarmingOptions();
        var limit = Math.Clamp(query.MaxResults, 1, warming.EffectiveMaxTilesPerWarm);
        var cutoff = _clock.GetUtcNow() - warming.EffectiveWindow;

        lock (_gate)
        {
            return _entries.Values
                .Where(entry => entry.LastRequestedAt >= cutoff && MatchesQuery(entry, query))
                .OrderByDescending(static entry => entry.HitCount)
                .ThenByDescending(static entry => entry.LastRequestedAt)
                .Take(limit)
                .Select(static entry => entry.ToSnapshot())
                .ToArray();
        }
    }

    internal HotTileTrackerSnapshot GetSnapshot(int topLimit)
    {
        var warming = CurrentWarmingOptions();
        var limit = Math.Clamp(topLimit, 0, 50);
        var cutoff = _clock.GetUtcNow() - warming.EffectiveWindow;

        lock (_gate)
        {
            var active = _entries.Values
                .Where(entry => entry.LastRequestedAt >= cutoff)
                .ToArray();

            var top = limit == 0
                ? []
                : active
                    .OrderByDescending(static entry => entry.HitCount)
                    .ThenByDescending(static entry => entry.LastRequestedAt)
                    .Take(limit)
                    .Select(static entry => entry.ToSnapshot())
                    .ToArray();

            return new HotTileTrackerSnapshot
            {
                TrackedCount = active.Length,
                MaxTrackedTiles = warming.EffectiveMaxTrackedTiles,
                TotalRecordedRequests = _totalRecordedRequests,
                TopTiles = top,
            };
        }
    }

    internal static bool IsValidRelativeTilePath(string? pathAndQuery)
    {
        if (string.IsNullOrWhiteSpace(pathAndQuery)
            || pathAndQuery.Length > MaxPathLength
            || pathAndQuery[0] != '/'
            || pathAndQuery.StartsWith("//", StringComparison.Ordinal)
            || pathAndQuery.Contains('\\'))
        {
            return false;
        }

        foreach (var ch in pathAndQuery)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                return false;
            }
        }

        return true;
    }

    private SharedCacheWarmingOptions CurrentWarmingOptions()
        => options?.CurrentValue.Warming ?? new SharedCacheWarmingOptions();

    private static bool ShouldTrackRequest(HttpContext context)
        => SharedCacheResponse.DeclaredClass(context) == ResponseCacheClass.Tile
           && HttpMethods.IsGet(context.Request.Method)
           && RequestAnonymity.IsAnonymous(context)
           && !ResponseAccessVerdict.Restricted(context)
           && context.Response.StatusCode == StatusCodes.Status200OK
           && !context.Request.Headers.ContainsKey(WarmRequestHeader);

    private static string? BuildPathAndQuery(HttpRequest request)
    {
        var path = request.Path.Value;
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var filteredQuery = BuildFilteredQueryString(request.Query);
        var full = filteredQuery.Length > 0 ? string.Concat(path, filteredQuery) : path;
        return IsValidRelativeTilePath(full) ? full : null;
    }

    private static string BuildFilteredQueryString(IQueryCollection query)
    {
        if (query.Count == 0)
        {
            return string.Empty;
        }

        List<string>? pairs = null;
        foreach (var entry in query)
        {
            if (!AllowedQueryParameters.Contains(entry.Key))
            {
                continue;
            }

            var encodedKey = Uri.EscapeDataString(entry.Key.ToLowerInvariant());
            foreach (var rawValue in entry.Value)
            {
                if (!string.IsNullOrEmpty(rawValue))
                {
                    (pairs ??= []).Add($"{encodedKey}={Uri.EscapeDataString(rawValue)}");
                }
            }
        }

        if (pairs is null || pairs.Count == 0)
        {
            return string.Empty;
        }

        pairs.Sort(StringComparer.Ordinal);
        return "?" + string.Join('&', pairs);
    }

    private static string[] CollectResponseTags(HttpContext context, SharedCacheSubject? subject)
    {
        var routeService = context.Request.RouteValues.TryGetValue("serviceId", out var raw) ? raw?.ToString() : null;
        var baseTags = CdnCacheTags.ForResponse(subject, context.Request.Path, routeService);
        var tileOptions = context.RequestServices?.GetService<IOptions<TileOptions>>()?.Value ?? new TileOptions();
        var regionTags = CdnTileRegionTags.ForNativeTile(context.Request.Path, tileOptions);
        return regionTags.Length == 0 ? baseTags : [.. baseTags, .. regionTags];
    }

    private void EnsureCapacityLocked(int maxEntries, DateTimeOffset cutoff)
    {
        if (_entries.Count < maxEntries)
        {
            return;
        }

        var expired = _entries
            .Where(pair => pair.Value.LastRequestedAt < cutoff)
            .Select(static pair => pair.Key)
            .ToArray();
        foreach (var key in expired)
        {
            _entries.Remove(key);
        }

        while (_entries.Count >= maxEntries)
        {
            var coldestKey = FindColdestKeyLocked();
            if (coldestKey is null)
            {
                break;
            }

            _entries.Remove(coldestKey);
        }
    }

    private string? FindColdestKeyLocked()
    {
        string? coldestKey = null;
        long lowestHits = long.MaxValue;
        var oldestAt = DateTimeOffset.MaxValue;

        foreach (var (key, entry) in _entries)
        {
            if (entry.HitCount < lowestHits || (entry.HitCount == lowestHits && entry.LastRequestedAt < oldestAt))
            {
                lowestHits = entry.HitCount;
                oldestAt = entry.LastRequestedAt;
                coldestKey = key;
            }
        }

        return coldestKey;
    }

    private static bool MatchesQuery(TrackedTile entry, HotTileQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.ServiceId)
            && !string.Equals(entry.ServiceId, query.ServiceId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.LayerId)
            && !string.Equals(entry.LayerId, query.LayerId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (query.PurgeTargets is not { Count: > 0 } targets)
        {
            return true;
        }

        return targets.Any(target => MatchesPurgeTarget(entry, target));
    }

    private static bool MatchesPurgeTarget(TrackedTile entry, string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        if (string.Equals(target, "/*", StringComparison.Ordinal))
        {
            return true;
        }

        if (CdnCacheTags.IsTagInvalidation(target))
        {
            var tagName = target[CdnCacheTags.InvalidationPrefix.Length..];
            return entry.Tags.Any(tag => string.Equals(tag, tagName, StringComparison.OrdinalIgnoreCase));
        }

        if (target.EndsWith('*'))
        {
            var prefix = target[..^1];
            return entry.PathAndQuery.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(entry.PathAndQuery, target, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TrackedTile
    {
        public TrackedTile(HotTileObservation observation, DateTimeOffset now)
        {
            PathAndQuery = observation.PathAndQuery;
            ServiceId = observation.Subject?.ServiceId;
            LayerId = observation.Subject?.LayerId;
            Tags = observation.CacheTags.Count > 0 ? [.. observation.CacheTags] : [];
            HitCount = 1;
            LastRequestedAt = now;
        }

        public string PathAndQuery { get; }
        public string? ServiceId { get; private set; }
        public string? LayerId { get; private set; }
        public string[] Tags { get; private set; }
        public long HitCount { get; set; }
        public DateTimeOffset LastRequestedAt { get; set; }

        public void UpdateMetadata(SharedCacheSubject? subject, IReadOnlyList<string> tags)
        {
            if (subject is not null)
            {
                ServiceId ??= subject.ServiceId;
                LayerId ??= subject.LayerId;
            }

            if (tags.Count > 0 && Tags.Length == 0)
            {
                Tags = [.. tags];
            }
        }

        public HotTileEntrySnapshot ToSnapshot()
            => new()
            {
                PathAndQuery = PathAndQuery,
                ServiceId = ServiceId,
                LayerId = LayerId,
                HitCount = HitCount,
                LastRequestedAt = LastRequestedAt,
            };
    }
}

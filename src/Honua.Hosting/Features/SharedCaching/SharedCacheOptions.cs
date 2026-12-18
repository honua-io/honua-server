// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.SharedCaching;

internal sealed class SharedCacheOptions
{
    public const string SectionName = "SharedCache";

    private const int OneDaySeconds = 86_400;

    public SharedCacheLifetime Tile { get; set; } =
        new() { MaxAgeSeconds = 60, SharedMaxAgeSeconds = 300, StaleWhileRevalidateSeconds = 60 };

    // A tile requested at its layer's current generation (TileGeneration): an edit moves clients to a new
    // address, but a map already open keeps this one, so it is a purge-backed lifetime.
    public SharedCacheLifetime GenerationTile { get; set; } =
        new() { MaxAgeSeconds = 60, SharedMaxAgeSeconds = OneDaySeconds, StaleWhileRevalidateSeconds = 60 };

    public SharedCacheLifetime FeatureQuery { get; set; } =
        new() { MaxAgeSeconds = 0, SharedMaxAgeSeconds = 30, StaleWhileRevalidateSeconds = 30 };

    public SharedCacheLifetime MetadataDocument { get; set; } =
        new() { MaxAgeSeconds = 30, SharedMaxAgeSeconds = 60 };

    public SharedCacheLifetime StaticObject { get; set; } =
        new() { MaxAgeSeconds = 60, SharedMaxAgeSeconds = 300 };

    // Lets the CDN keep serving the last good public tile or query while the origin is unreachable.
    public int StaleIfErrorSeconds { get; set; } = OneDaySeconds;

    // Keyed "{serviceId}/{layerId}"; replaces the product default and the tileset lifetime for that layer.
    public Dictionary<string, SharedCacheLifetime> Layers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public SharedCacheEmergency Emergency { get; set; } = new();

    public SharedCachePurgeBacked PurgeBacked { get; set; } = new();

    // The response header the CDN reads cache tags from (its cache-tag configuration names the same header). Empty: no
    // tags are sent and edits invalidate by path.
    public string? CacheTagHeader { get; set; }

    public CdnPurgeBudgetOptions PurgeBudget { get; set; } = new();

    public SharedCacheWarmingOptions Warming { get; set; } = new();

    internal bool CacheTagsEnabled => !string.IsNullOrWhiteSpace(CacheTagHeader);

    // Generation-addressed tiles get a purge-backed lifetime whenever tags are on, so edit purges then always need
    // their retries and the failure shared between tasks.
    internal bool IssuesPurgeBackedLifetimes => CacheTagsEnabled;

    // How long a CDN may still hold a copy stored with a purge-backed lifetime, including stale-while-revalidate.
    internal TimeSpan LongestPurgeBackedLifetime => TimeSpan.FromSeconds(Math.Max(
        PurgeBacked.LongestSharedLifetimeSeconds,
        Math.Max(0, GenerationTile.SharedMaxAgeSeconds) + Math.Max(0, GenerationTile.StaleWhileRevalidateSeconds)));

    internal SharedCacheLifetime DefaultFor(ResponseCacheClass cacheClass) => cacheClass switch
    {
        ResponseCacheClass.Tile => Tile,
        ResponseCacheClass.FeatureQuery => FeatureQuery,
        ResponseCacheClass.MetadataDocument => MetadataDocument,
        ResponseCacheClass.StaticObject => StaticObject,
        _ => throw new ArgumentOutOfRangeException(nameof(cacheClass), cacheClass, null),
    };
}

// One step, reversible, and it leaves every stored per-layer lifetime untouched.
internal sealed class SharedCacheEmergency
{
    internal static readonly SharedCacheLifetime Lifetime = new() { MaxAgeSeconds = 0, SharedMaxAgeSeconds = 15 };

    public bool AllPublicLayers { get; set; }

    public List<string> Layers { get; set; } = [];

    // Layers are named "{serviceId}/{layerId}".
    internal bool AppliesTo(SharedCacheSubject? subject)
        => AllPublicLayers
           || (subject?.LayerKey is { } layerKey && Layers.Contains(layerKey, StringComparer.OrdinalIgnoreCase));
}

// Edit purges stop for the rest of the UTC month once the count is reached. Zero disables the cap.
// The unit cost is whatever the operator records; the product does not embed a vendor price.
internal sealed class CdnPurgeBudgetOptions
{
    internal const int DefaultMonthlyEditSubmissions = 1000;

    public int MonthlyEditSubmissions { get; set; } = DefaultMonthlyEditSubmissions;

    public decimal EstimatedCostPerSubmission { get; set; }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Honua.ServiceDefaults;

namespace Honua.Infrastructure.Scene;

internal enum SceneOriginKind
{
    Local,
    ObjectStore,
}

internal enum SceneOriginOperation
{
    Metadata,
    Read,
    RangeRead,
    Hydrate,
    Upload,
    Delete,
}

internal enum SceneOriginOutcome
{
    Ok,
    NotFound,
    RevisionChanged,
    Invalid,
    Error,
}

internal enum SceneDeliverySurface
{
    Tileset,
    Asset,
    Copc,
    OpenUsd,
    I3s,
    GeoVolumes,
    Terrain,
}

internal enum SceneAccessTier
{
    Public,
    Protected,
}

internal enum SceneCacheSurface
{
    Tileset,
    Asset,
    Copc,
    OpenUsd,
    I3s,
    GeoVolumes,
    Terrain,
    Hydration,
}

internal enum SceneCacheOutcome
{
    Hit,
    Miss,
    NotModified,
    Bypass,
}

internal sealed record SceneDeliverySurfaceMetadata(SceneDeliverySurface Surface);

internal readonly record struct SceneOriginEvent(
    SceneOriginKind Origin,
    SceneOriginOperation Operation,
    SceneOriginOutcome Outcome);

// Every label value comes from a closed enum so scene IDs, paths, tenants, tokens and signed URLs
// can never enter a Prometheus series.
internal static class SceneDeliveryMetrics
{
    private const string OriginLabel = "origin";
    private const string OperationLabel = "operation";
    private const string OutcomeLabel = "outcome";
    private const string SurfaceLabel = "surface";
    private const string AccessTierLabel = "access_tier";
    private const string CacheOutcomeLabel = "cache_outcome";

    // A declared unit would be appended to the exported series name, so units live in the names.
    private static readonly Counter<long> OriginRequests = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_origin_requests_total",
        unit: null,
        "Scene origin storage operations by origin kind, operation and outcome.");

    private static readonly Counter<long> OriginBytes = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_origin_bytes_total",
        unit: null,
        "Scene bytes read from or written to local disk or object storage by origin kind, operation and outcome.");

    private static readonly Counter<long> EgressBytes = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_egress_bytes_total",
        unit: null,
        "Scene response payload bytes sent to clients by surface and access tier.");

    private static readonly Counter<long> CacheResponses = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_cache_responses_total",
        unit: null,
        "Scene cache outcomes across serving responses and local hydration caches.");

    public static void RecordOriginRequest(SceneOriginEvent originEvent)
        => OriginRequests.Add(1, OriginTags(originEvent));

    public static void RecordOriginBytes(SceneOriginEvent originEvent, long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        OriginBytes.Add(bytes, OriginTags(originEvent));
    }

    private static TagList OriginTags(SceneOriginEvent originEvent)
        => new()
        {
            { OriginLabel, ToWireValue(originEvent.Origin) },
            { OperationLabel, ToWireValue(originEvent.Operation) },
            { OutcomeLabel, ToWireValue(originEvent.Outcome) },
        };

    public static void RecordEgressBytes(
        SceneDeliverySurface surface,
        SceneAccessTier accessTier,
        long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        EgressBytes.Add(bytes, new TagList
        {
            { SurfaceLabel, ToWireValue(surface) },
            { AccessTierLabel, ToWireValue(accessTier) },
        });
    }

    public static void RecordCacheResponse(SceneCacheSurface surface, SceneCacheOutcome outcome)
        => CacheResponses.Add(1, new TagList
        {
            { SurfaceLabel, ToWireValue(surface) },
            { CacheOutcomeLabel, ToWireValue(outcome) },
        });

    public static SceneCacheSurface ToCacheSurface(SceneDeliverySurface surface) => surface switch
    {
        SceneDeliverySurface.Tileset => SceneCacheSurface.Tileset,
        SceneDeliverySurface.Asset => SceneCacheSurface.Asset,
        SceneDeliverySurface.Copc => SceneCacheSurface.Copc,
        SceneDeliverySurface.OpenUsd => SceneCacheSurface.OpenUsd,
        SceneDeliverySurface.I3s => SceneCacheSurface.I3s,
        SceneDeliverySurface.GeoVolumes => SceneCacheSurface.GeoVolumes,
        SceneDeliverySurface.Terrain => SceneCacheSurface.Terrain,
        _ => throw new ArgumentOutOfRangeException(nameof(surface), surface, "Unknown scene delivery surface."),
    };

    internal static string ToWireValue(SceneOriginKind origin) => origin switch
    {
        SceneOriginKind.Local => "local",
        SceneOriginKind.ObjectStore => "object_store",
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Unknown scene origin kind."),
    };

    internal static string ToWireValue(SceneOriginOperation operation) => operation switch
    {
        SceneOriginOperation.Metadata => "metadata",
        SceneOriginOperation.Read => "read",
        SceneOriginOperation.RangeRead => "range_read",
        SceneOriginOperation.Hydrate => "hydrate",
        SceneOriginOperation.Upload => "upload",
        SceneOriginOperation.Delete => "delete",
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown scene origin operation."),
    };

    internal static string ToWireValue(SceneOriginOutcome outcome) => outcome switch
    {
        SceneOriginOutcome.Ok => "ok",
        SceneOriginOutcome.NotFound => "not_found",
        SceneOriginOutcome.RevisionChanged => "revision_changed",
        SceneOriginOutcome.Invalid => "invalid",
        SceneOriginOutcome.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown scene origin outcome."),
    };

    internal static string ToWireValue(SceneDeliverySurface surface) => surface switch
    {
        SceneDeliverySurface.Tileset => "tileset",
        SceneDeliverySurface.Asset => "asset",
        SceneDeliverySurface.Copc => "copc",
        SceneDeliverySurface.OpenUsd => "openusd",
        SceneDeliverySurface.I3s => "i3s",
        SceneDeliverySurface.GeoVolumes => "geovolumes",
        SceneDeliverySurface.Terrain => "terrain",
        _ => throw new ArgumentOutOfRangeException(nameof(surface), surface, "Unknown scene delivery surface."),
    };

    internal static string ToWireValue(SceneAccessTier accessTier) => accessTier switch
    {
        SceneAccessTier.Public => "public",
        SceneAccessTier.Protected => "protected",
        _ => throw new ArgumentOutOfRangeException(nameof(accessTier), accessTier, "Unknown scene access tier."),
    };

    internal static string ToWireValue(SceneCacheSurface surface) => surface switch
    {
        SceneCacheSurface.Tileset => "tileset",
        SceneCacheSurface.Asset => "asset",
        SceneCacheSurface.Copc => "copc",
        SceneCacheSurface.OpenUsd => "openusd",
        SceneCacheSurface.I3s => "i3s",
        SceneCacheSurface.GeoVolumes => "geovolumes",
        SceneCacheSurface.Terrain => "terrain",
        SceneCacheSurface.Hydration => "hydration",
        _ => throw new ArgumentOutOfRangeException(nameof(surface), surface, "Unknown scene cache surface."),
    };

    internal static string ToWireValue(SceneCacheOutcome outcome) => outcome switch
    {
        SceneCacheOutcome.Hit => "hit",
        SceneCacheOutcome.Miss => "miss",
        SceneCacheOutcome.NotModified => "not_modified",
        SceneCacheOutcome.Bypass => "bypass",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown scene cache outcome."),
    };
}

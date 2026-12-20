// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;

namespace Honua.Infrastructure.Caching;

internal readonly record struct TileGenerationRequest(
    ICloudFileStorage? Storage,
    CloudStorageOptions? StorageOptions,
    IChangeTracker? ChangeTracker)
{
    public TimeProvider? TimeProvider { get; init; }
    public string? ScopeKey { get; init; }
}

internal static class CloudTileGenerationCache
{
    private readonly record struct Observation(long Generation, long ObservedTicks);

    private const int MaxCachedScopes = 1024;
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(2);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Observation> ObservationsByScope = new(StringComparer.Ordinal);

    internal static (string TenantId, string ActiveSchema) ResolveScope(HttpContext context)
    {
        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context) ?? string.Empty;
        var activeSchema = SchemaContext.AmbientCurrentSchema
            ?? context.RequestServices?.GetService<ISchemaContext>()?.CurrentSchema
            ?? string.Empty;
        return (tenantId, activeSchema);
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            ObservationsByScope.Clear();
        }
    }

    // A failed generation read keeps the last observation for that scope, or zero if never observed.
    internal static async Task<long> ResolveAsync(
        TileGenerationRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Storage is null || request.StorageOptions?.Enabled == false || request.ChangeTracker is null)
        {
            return 0;
        }

        var scopeKey = request.ScopeKey ?? CloudTileCache.FormatScopeKey(null, null);
        var nowTicks = (request.TimeProvider ?? TimeProvider.System).GetUtcNow().UtcTicks;
        if (TryReadFresh(scopeKey, nowTicks, out var cached))
        {
            return cached;
        }

        try
        {
            var generation = await request.ChangeTracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
            Store(scopeKey, generation, nowTicks);
            return generation;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return HoldPreviousOnFailure(scopeKey, nowTicks);
        }
    }

    private static bool TryReadFresh(string scopeKey, long nowTicks, out long generation)
    {
        lock (Gate)
        {
            if (ObservationsByScope.TryGetValue(scopeKey, out var cached)
                && nowTicks - cached.ObservedTicks < Freshness.Ticks)
            {
                generation = cached.Generation;
                return true;
            }
        }

        generation = 0;
        return false;
    }

    private static void Store(string scopeKey, long generation, long observedTicks)
    {
        lock (Gate)
        {
            StoreLocked(scopeKey, generation, observedTicks);
        }
    }

    private static long HoldPreviousOnFailure(string scopeKey, long nowTicks)
    {
        lock (Gate)
        {
            var held = ObservationsByScope.TryGetValue(scopeKey, out var previous) ? previous.Generation : 0;
            StoreLocked(scopeKey, held, nowTicks);
            return held;
        }
    }

    private static void StoreLocked(string scopeKey, long generation, long observedTicks)
    {
        if (!ObservationsByScope.ContainsKey(scopeKey) && ObservationsByScope.Count >= MaxCachedScopes)
        {
            var expired = ObservationsByScope
                .Where(pair => observedTicks - pair.Value.ObservedTicks >= Freshness.Ticks)
                .Select(static pair => pair.Key)
                .ToArray();
            foreach (var key in expired)
            {
                ObservationsByScope.Remove(key);
            }

            if (ObservationsByScope.Count >= MaxCachedScopes)
            {
                ObservationsByScope.Clear();
            }
        }

        ObservationsByScope[scopeKey] = new Observation(generation, observedTicks);
    }
}

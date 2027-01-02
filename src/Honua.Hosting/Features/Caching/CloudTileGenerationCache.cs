// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Infrastructure.Caching;

internal readonly record struct TileGenerationRequest(
    ICloudFileStorage? Storage,
    CloudStorageOptions? StorageOptions,
    IChangeTracker? ChangeTracker)
{
    public TimeProvider? TimeProvider { get; init; }
    public string? ScopeKey { get; init; }
    public required ILogger Logger { get; init; }

    public static TileGenerationRequest FromServices(
        IServiceProvider services,
        ICloudFileStorage? storage,
        CloudStorageOptions? storageOptions)
        => new(storage, storageOptions, services.GetService<IChangeTracker>())
        {
            Logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(CloudTileGenerationCache))
                ?? NullLogger.Instance
        };
}

internal static partial class CloudTileGenerationCache
{
    private readonly record struct Observation(
        long Generation,
        long ObservedTicks,
        long? LastFailureReportedTicks = null);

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
        if (TryReadFresh(scopeKey, nowTicks) is { } cached)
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
            var (held, shouldReport) = HoldPreviousOnFailure(scopeKey, nowTicks);
            if (shouldReport)
            {
                HonuaTelemetry.RecordException(Activity.Current, ex);
                Log.GenerationReadFailed(request.Logger, scopeKey, held, ex);
            }

            return held;
        }
    }

    private static long? TryReadFresh(string scopeKey, long nowTicks)
    {
        lock (Gate)
        {
            if (ObservationsByScope.TryGetValue(scopeKey, out var cached)
                && nowTicks - cached.ObservedTicks < Freshness.Ticks)
            {
                return cached.Generation;
            }
        }

        return null;
    }

    private static void Store(string scopeKey, long generation, long observedTicks)
    {
        lock (Gate)
        {
            StoreLocked(scopeKey, new Observation(generation, observedTicks));
        }
    }

    private static (long HeldGeneration, bool ShouldReportFailure) HoldPreviousOnFailure(string scopeKey, long nowTicks)
    {
        lock (Gate)
        {
            var hasPrevious = ObservationsByScope.TryGetValue(scopeKey, out var previous);
            var held = hasPrevious ? previous.Generation : 0;
            var shouldReport = !hasPrevious
                || previous.LastFailureReportedTicks is not { } lastReported
                || nowTicks - lastReported >= Freshness.Ticks;
            var reportedTicks = shouldReport ? nowTicks : previous.LastFailureReportedTicks;
            StoreLocked(scopeKey, new Observation(held, nowTicks, reportedTicks));
            return (held, shouldReport);
        }
    }

    private static void StoreLocked(string scopeKey, Observation observation)
    {
        if (!ObservationsByScope.ContainsKey(scopeKey) && ObservationsByScope.Count >= MaxCachedScopes)
        {
            var expired = ObservationsByScope
                .Where(pair => observation.ObservedTicks - pair.Value.ObservedTicks >= Freshness.Ticks)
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

        ObservationsByScope[scopeKey] = observation;
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 1151,
            Level = LogLevel.Warning,
            Message = "Failed to resolve cloud tile cache generation for scope {ScopeKey}; holding previous generation {HeldGeneration}")]
        public static partial void GenerationReadFailed(
            ILogger logger,
            string scopeKey,
            long heldGeneration,
            Exception exception);
    }
}

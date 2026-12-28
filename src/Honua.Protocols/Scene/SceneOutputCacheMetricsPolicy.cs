// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Scene;
using Microsoft.AspNetCore.OutputCaching;

namespace Honua.Protocols.Scene;

// Records low-cardinality cache hits and public egress bytes when ASP.NET Core OutputCache
// replays a cached scene or terrain response without invoking the route handler.
internal sealed class SceneOutputCacheMetricsPolicy : IOutputCachePolicy
{
    public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        var metadata = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<SceneDeliverySurfaceMetadata>();
        if (metadata is null)
        {
            return ValueTask.CompletedTask;
        }

        var surface = metadata.Surface;
        var cacheSurface = SceneDeliveryMetrics.ToCacheSurface(surface);
        var isHead = HttpMethods.IsHead(context.HttpContext.Request.Method);
        var response = context.HttpContext.Response;
        response.OnStarting(() =>
        {
            if (response.StatusCode == StatusCodes.Status304NotModified)
            {
                SceneDeliveryMetrics.RecordCacheResponse(cacheSurface, SceneCacheOutcome.NotModified);
                return Task.CompletedTask;
            }

            SceneDeliveryMetrics.RecordCacheResponse(cacheSurface, SceneCacheOutcome.Hit);
            if (!isHead && response.StatusCode == StatusCodes.Status200OK && response.ContentLength is > 0 and var bytes)
            {
                SceneDeliveryMetrics.RecordEgressBytes(surface, SceneAccessTier.Public, bytes);
            }

            return Task.CompletedTask;
        });

        return ValueTask.CompletedTask;
    }

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}

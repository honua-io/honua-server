// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;

namespace Honua.Server.Features.Infrastructure.Configuration;

// Access decisions and cache replay in one request share the generation captured when it started. A live
// stream outlives that generation, so each of its access re-checks reads the current one from Postgres.
// Work outside a request takes the generation this task observed last.
internal sealed class RequestConfigurationGeneration(
    ConfigurationRuntimeRefresh refresh,
    IHttpContextAccessor contexts)
    : IConfigurationGenerationSource
{
    internal static readonly object ContextKey = new();

    public Task<long> GetGenerationAsync(CancellationToken cancellationToken)
    {
        if (contexts.HttpContext is not { } context)
        {
            return refresh.GetCurrentGenerationAsync(cancellationToken);
        }

        if (context.Features.Get<LiveStreamPolicyRefreshFeature>() is not null)
        {
            return refresh.RefreshAsync(cancellationToken);
        }

        return context.Items[ContextKey] is long generation
            ? Task.FromResult(generation)
            : refresh.GetCurrentGenerationAsync(cancellationToken);
    }
}

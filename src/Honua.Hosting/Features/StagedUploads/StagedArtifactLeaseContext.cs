// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.StagedUploads;

// A hold outlives the request that made it, so every call to the lease store opens its own scope.
internal sealed partial class StagedArtifactLeaseContext(IServiceScopeFactory scopes, TimeSpan duration, ILogger logger)
{
    private static readonly TimeSpan _releaseTimeout = TimeSpan.FromSeconds(10);

    public TimeSpan Duration => duration;

    public ILogger Logger => logger;

    public async Task<T> UseAsync<T>(Func<IStagedArtifactLeases, Task<T>> use)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<IStagedArtifactLeases>()).ConfigureAwait(false);
    }

    // The job's outcome is already decided here, and an unreleased lease ends by itself.
    public async Task ReleaseAsync(StagedArtifactClaim claim)
    {
        try
        {
            using var timeout = new CancellationTokenSource(_releaseTimeout);
            await UseAsync(async leases =>
            {
                await leases.ReleaseAsync(claim, timeout.Token).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogReleaseFailed(logger, claim.HolderId, exception.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 8563, Level = LogLevel.Warning,
        Message = "The staged upload lease of {HolderId} could not be released ({ErrorType}); it ends by itself.")]
    private static partial void LogReleaseFailed(ILogger logger, string holderId, string errorType);
}

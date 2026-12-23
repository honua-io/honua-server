// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.StagedUploads;

// Lets any job use a staged upload as its source. A job outlives the request that submitted it, so every
// lease operation runs in a scope of its own.
internal sealed class StagedArtifactHolds(
    IServiceScopeFactory scopes,
    IOptions<StagedUploadOptions> options,
    ILogger<HeldStagedArtifact> logger)
{
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromMinutes(5);

    // Fails as not found when the owner in the claim did not upload the artifact. The caller disposes the
    // result when its job ends, whatever the outcome.
    public async Task<HeldStagedArtifact> HoldAsync(StagedArtifactClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var duration = options.Value.MaxLeaseDuration < _leaseDuration ? options.Value.MaxLeaseDuration : _leaseDuration;
        await using var scope = scopes.CreateAsyncScope();
        var artifact = await scope.ServiceProvider.GetRequiredService<IStagedArtifactLeases>()
            .ClaimAsync(claim, duration, cancellationToken).ConfigureAwait(false);
        return new HeldStagedArtifact(artifact, claim, new StagedArtifactLeaseContext(scopes, duration, logger));
    }
}

internal sealed record StagedArtifactLeaseContext(IServiceScopeFactory Scopes, TimeSpan Duration, ILogger Logger);

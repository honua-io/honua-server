// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Core.Features.StagedUploads.Abstractions;

// How a job holds and reads a staged artifact. An artifact with a live lease is not reclaimed, even after it expires.
// Claiming again under a live lease extends it, so a restarted job can always begin with ClaimAsync.
public interface IStagedArtifactLeases
{
    Task<StagedArtifactReference> ClaimAsync(StagedArtifactClaim claim, TimeSpan duration, CancellationToken cancellationToken = default);

    Task RenewAsync(StagedArtifactClaim claim, TimeSpan duration, CancellationToken cancellationToken = default);

    Task ReleaseAsync(StagedArtifactClaim claim, CancellationToken cancellationToken = default);

    Task<Stream> OpenReadAsync(StagedArtifactClaim claim, CancellationToken cancellationToken = default);
}

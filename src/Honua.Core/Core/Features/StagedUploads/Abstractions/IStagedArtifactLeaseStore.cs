// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Core.Features.StagedUploads.Abstractions;

public readonly record struct StagedArtifactHold(StagedUploadSessionKey Session, string HolderId);

public interface IStagedArtifactLeaseStore
{
    Task<StagedUploadSession> ClaimAsync(StagedArtifactHold hold, TimeSpan duration, CancellationToken cancellationToken = default);

    Task RenewAsync(StagedArtifactHold hold, TimeSpan duration, CancellationToken cancellationToken = default);

    Task ReleaseAsync(StagedArtifactHold hold, CancellationToken cancellationToken = default);

    // Returns the session only while the hold has a live lease.
    Task<StagedUploadSession> GetHeldAsync(StagedArtifactHold hold, CancellationToken cancellationToken = default);
}

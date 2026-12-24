// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.StagedUploads;

internal sealed class StagedArtifactLeases(
    IStagedArtifactLeaseStore leases, IStagedContentStore content, IOptions<StagedUploadOptions> options) : IStagedArtifactLeases
{
    public async Task<StagedArtifact> ClaimAsync(
        StagedArtifactClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var session = await leases.ClaimAsync(ToHold(claim), ValidDuration(duration), cancellationToken).ConfigureAwait(false);
        return new StagedArtifact(StagedArtifactReference.For(session), session.Request.FileName);
    }

    public Task RenewAsync(StagedArtifactClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
        => leases.RenewAsync(ToHold(claim), ValidDuration(duration), cancellationToken);

    public Task ReleaseAsync(StagedArtifactClaim claim, CancellationToken cancellationToken = default)
        => leases.ReleaseAsync(ToHold(claim), cancellationToken);

    public async Task<Stream> OpenReadAsync(StagedArtifactClaim claim, CancellationToken cancellationToken = default)
    {
        var session = await leases.GetHeldAsync(ToHold(claim), cancellationToken).ConfigureAwait(false);
        return await content.OpenReadAsync(session.SessionId, session.ContentKey!, cancellationToken).ConfigureAwait(false);
    }

    private TimeSpan ValidDuration(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(duration, options.Value.MaxLeaseDuration);
        return duration;
    }

    private static StagedArtifactHold ToHold(StagedArtifactClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(claim.HolderId);
        return StagedArtifactReference.TryParseSessionId(claim.Reference, out var sessionId)
            ? new StagedArtifactHold(new StagedUploadSessionKey(claim.OwnerId, sessionId), claim.HolderId)
            : throw new StagedUploadException(StagedUploadFailure.InvalidRequest, "The staged artifact reference is not valid.");
    }
}

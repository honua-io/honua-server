// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.StagedUploads;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

// Leases without a database, for what a holder asks of them and what it does when they fail.
internal sealed class RecordingArtifactLeases(byte[] content) : IStagedArtifactLeases
{
    private readonly ConcurrentQueue<string> _calls = new();
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static StagedArtifactClaim Claim { get; } = new("honua-staged:v1:0f8fad5bd9cb469fa16570867728950e", "owner", "job-1");

    public Exception? RenewalFailure { get; set; }

    public Exception? ClaimFailure { get; set; }

    // A database call interrupted by cancellation can fail with its own error instead of a cancellation.
    public bool FailRenewalsWhenCancelled { get; set; }

    public IReadOnlyCollection<string> Calls => _calls;

    public Task Released => _released.Task.WaitAsync(TimeSpan.FromSeconds(10));

    public StagedArtifactHolds NewHolds(TimeSpan leaseDuration)
    {
        var services = new ServiceCollection().AddScoped<IStagedArtifactLeases>(_ => this).BuildServiceProvider();
        return new StagedArtifactHolds(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new StagedUploadOptions { MaxLeaseDuration = leaseDuration }),
            NullLogger<HeldStagedArtifact>.Instance);
    }

    public Task<HeldStagedArtifact> HoldAsync() => NewHolds(TimeSpan.FromMinutes(1)).HoldAsync(Claim, CancellationToken.None);

    public Task<StagedArtifact> ClaimAsync(StagedArtifactClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        _calls.Enqueue($"claim {claim.HolderId}");
        if (ClaimFailure is not null)
        {
            return Task.FromException<StagedArtifact>(ClaimFailure);
        }

        var reference = new StagedArtifactReference
        {
            Reference = claim.Reference,
            Submitter = claim.OwnerId,
            MediaType = "application/octet-stream",
            SizeBytes = content.Length,
            Sha256 = new string('0', 64),
            CreatedAt = DateTimeOffset.UnixEpoch,
            ExpiresAt = DateTimeOffset.MaxValue,
        };
        return Task.FromResult(new StagedArtifact(reference, "upload.bin"));
    }

    public async Task RenewAsync(StagedArtifactClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        _calls.Enqueue("renew");
        if (FailRenewalsWhenCancelled)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(_ => { }, CancellationToken.None);
            throw new TimeoutException("connection closed");
        }

        if (RenewalFailure is not null)
        {
            throw RenewalFailure;
        }
    }

    public Task ReleaseAsync(StagedArtifactClaim claim, CancellationToken cancellationToken = default)
    {
        _calls.Enqueue($"release {claim.HolderId}");
        _released.TrySetResult();
        return Task.CompletedTask;
    }

    public Task<Stream> OpenReadAsync(StagedArtifactClaim claim, CancellationToken cancellationToken = default)
        => Task.FromResult<Stream>(new MemoryStream(content));
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.StagedUploads;

// A staged artifact under a lease that is renewed until disposal releases it. If the process stops first,
// the lease ends by itself and the artifact returns to its normal retention.
internal sealed partial class HeldStagedArtifact : IAsyncDisposable
{
    private const int RenewalsPerLease = 3;
    private static readonly TimeSpan _releaseTimeout = TimeSpan.FromSeconds(10);

    private readonly StagedArtifactClaim _claim;
    private readonly StagedArtifactLeaseContext _context;
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _released = new();
    private readonly Task _renewal;
    private int _disposed;

    internal HeldStagedArtifact(StagedArtifact artifact, StagedArtifactClaim claim, StagedArtifactLeaseContext context)
    {
        Artifact = artifact;
        _claim = claim;
        _context = context;
        _renewal = RenewUntilReleasedAsync(_released.Token);
    }

    public StagedArtifact Artifact { get; }

    public async Task<T> ReadAsync<T>(Func<Stream, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        await using var scope = _context.Scopes.CreateAsyncScope();
        await using var content = await scope.ServiceProvider.GetRequiredService<IStagedArtifactLeases>()
            .OpenReadAsync(_claim, cancellationToken).ConfigureAwait(false);
        return await read(content, cancellationToken).ConfigureAwait(false);
    }

    // Stops the work when the lease is lost, because the artifact may then be removed under it.
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lost.Token);
        try
        {
            return await work(running.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new StagedUploadException(StagedUploadFailure.LeaseNotHeld, "The staged upload is no longer held for this job.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _released.CancelAsync().ConfigureAwait(false);
        await _renewal.ConfigureAwait(false);
        await ReleaseAsync().ConfigureAwait(false);
        _released.Dispose();
        _lost.Dispose();
    }

    private async Task ReleaseAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(_releaseTimeout);
            await UseLeasesAsync(leases => leases.ReleaseAsync(_claim, timeout.Token)).ConfigureAwait(false);
        }
        // The job's outcome is already decided, and an unreleased lease ends by itself.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ReleaseFailed(_context.Logger, _claim.HolderId, exception.GetType().Name);
        }
    }

    private async Task RenewUntilReleasedAsync(CancellationToken released)
    {
        var interval = _context.Duration / RenewalsPerLease;
        var renewedAt = Stopwatch.GetTimestamp();
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(released).ConfigureAwait(false))
            {
                var attemptedAt = Stopwatch.GetTimestamp();
                switch (await TryRenewAsync(interval, released).ConfigureAwait(false))
                {
                    case RenewalResult.Renewed:
                        renewedAt = attemptedAt;
                        break;
                    // The next attempt could come after the lease has ended.
                    case RenewalResult.Failed when Stopwatch.GetElapsedTime(renewedAt) + interval < _context.Duration:
                        break;
                    default:
                        Log.LeaseLost(_context.Logger, _claim.HolderId);
                        await _lost.CancelAsync().ConfigureAwait(false);
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (released.IsCancellationRequested)
        {
            // Released: there is nothing left to renew.
        }
    }

    private async Task<RenewalResult> TryRenewAsync(TimeSpan timeout, CancellationToken released)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(released);
        attempt.CancelAfter(timeout);
        try
        {
            await UseLeasesAsync(leases => leases.RenewAsync(_claim, _context.Duration, attempt.Token)).ConfigureAwait(false);
            return RenewalResult.Renewed;
        }
        catch (StagedUploadException exception) when (exception.Failure is StagedUploadFailure.LeaseNotHeld or StagedUploadFailure.NotFound)
        {
            return RenewalResult.Lost;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !released.IsCancellationRequested)
        {
            Log.RenewalFailed(_context.Logger, _claim.HolderId, exception.GetType().Name);
            return RenewalResult.Failed;
        }
    }

    private async Task UseLeasesAsync(Func<IStagedArtifactLeases, Task> use)
    {
        await using var scope = _context.Scopes.CreateAsyncScope();
        await use(scope.ServiceProvider.GetRequiredService<IStagedArtifactLeases>()).ConfigureAwait(false);
    }

    private enum RenewalResult { Renewed, Failed, Lost }

    private static partial class Log
    {
        [LoggerMessage(EventId = 8561, Level = LogLevel.Warning,
            Message = "The staged upload lease of {HolderId} could not be renewed ({ErrorType}); it is tried again before the lease ends.")]
        public static partial void RenewalFailed(ILogger logger, string holderId, string errorType);

        [LoggerMessage(EventId = 8562, Level = LogLevel.Error,
            Message = "The staged upload lease of {HolderId} is lost; its work is stopped.")]
        public static partial void LeaseLost(ILogger logger, string holderId);

        [LoggerMessage(EventId = 8563, Level = LogLevel.Warning,
            Message = "The staged upload lease of {HolderId} could not be released ({ErrorType}); it ends by itself.")]
        public static partial void ReleaseFailed(ILogger logger, string holderId, string errorType);
    }
}

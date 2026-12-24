// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Unit")]
public sealed class HeldStagedArtifactTests
{
    private static readonly TimeSpan _shortLease = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(10);
    private readonly RecordingArtifactLeases _leases = new([1, 2, 3]);

    [UnitTest]
    public async Task RunAsync_WorkLongerThanTheLease_RenewsUntilItIsReleased()
    {
        var held = await _leases.NewHolds(_shortLease).HoldAsync(RecordingArtifactLeases.Claim, default);
        await held.RunAsync(async token =>
        {
            while (_leases.Calls.Count(call => call == "renew") < 4)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), token);
            }

            return true;
        }, default).WaitAsync(_patience);

        await held.DisposeAsync();
        await held.DisposeAsync();

        _leases.Calls.First().Should().Be("claim job-1");
        _leases.Calls.Last().Should().Be("release job-1");
        _leases.Calls.Count(call => call == "release job-1").Should().Be(1);
    }

    [UnitTest]
    public async Task RunAsync_LeaseTakenAway_StopsTheWorkAndReportsTheLoss()
    {
        _leases.RenewalFailure = new StagedUploadException(StagedUploadFailure.LeaseNotHeld, "gone");
        await using var held = await _leases.NewHolds(_shortLease).HoldAsync(RecordingArtifactLeases.Claim, default);

        await ShouldLoseTheLeaseAsync(() => held.RunAsync(WaitForeverAsync, default));

        _leases.Calls.Count(call => call == "renew").Should().Be(1, "a lease that is gone cannot be renewed");
    }

    [UnitTest]
    public async Task RunAsync_RenewalKeepsFailing_StopsTheWorkBeforeTheLeaseEnds()
    {
        _leases.RenewalFailure = new TimeoutException("database unavailable");
        await using var held = await _leases.NewHolds(TimeSpan.FromSeconds(10)).HoldAsync(RecordingArtifactLeases.Claim, default);
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        await Assert.ThrowsAsync<StagedUploadException>(() => held.RunAsync(WaitForeverAsync, default).WaitAsync(TimeSpan.FromSeconds(30)));

        System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).Should().BeLessThan(TimeSpan.FromSeconds(10));
        _leases.Calls.Count(call => call == "renew").Should().BeGreaterThan(1, "one failed renewal is tried again");
    }

    [UnitTest]
    public async Task RunAsync_CallerCancels_IsCancelledAndNotReportedAsALostLease()
    {
        using var caller = new CancellationTokenSource();
        await using var held = await _leases.HoldAsync();
        var work = held.RunAsync(WaitForeverAsync, caller.Token);

        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(_patience));
    }

    [UnitTest]
    public async Task DisposeAsync_WhileARenewalFails_StillReleases()
    {
        _leases.FailRenewalsWhenCancelled = true;
        var held = await _leases.NewHolds(_shortLease).HoldAsync(RecordingArtifactLeases.Claim, default);
        while (!_leases.Calls.Contains("renew"))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5)).WaitAsync(_patience);
        }

        await held.DisposeAsync();

        _leases.Calls.Last().Should().Be("release job-1");
    }

    [UnitTest]
    public async Task HoldAsync_ClaimFailsAfterItMayHaveCommitted_Releases()
    {
        _leases.ClaimFailure = new OperationCanceledException();

        await Assert.ThrowsAsync<OperationCanceledException>(_leases.HoldAsync);

        _leases.Calls.Should().Equal("claim job-1", "release job-1");
    }

    [UnitTest]
    public async Task HoldAsync_ClaimRefused_ReleasesNothing()
    {
        _leases.ClaimFailure = new StagedUploadException(StagedUploadFailure.NotFound, "unknown");

        await Assert.ThrowsAsync<StagedUploadException>(_leases.HoldAsync);

        _leases.Calls.Should().Equal("claim job-1");
    }

    private static async Task<bool> WaitForeverAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return true;
    }

    private static async Task ShouldLoseTheLeaseAsync(Func<Task> work)
        => (await Assert.ThrowsAsync<StagedUploadException>(() => work().WaitAsync(_patience))).Failure.Should().Be(StagedUploadFailure.LeaseNotHeld);
}

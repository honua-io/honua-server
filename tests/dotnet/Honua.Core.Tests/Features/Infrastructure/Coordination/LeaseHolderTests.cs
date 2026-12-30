// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Core.Tests.Features.Infrastructure.Coordination;

public sealed class LeaseHolderTests
{
    [UnitTest]
    public async Task RenewOnlyAsync_WhenLeaseExpiredAndReacquirable_FiresLeaseLostTokenWithoutReacquiring()
    {
        var store = Substitute.For<ILeaseStore>();
        store.TryAcquireAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.RenewAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);

        using var holder = new LeaseHolder(store, "test-lease", TimeSpan.FromSeconds(10));
        (await holder.TryAcquireAsync()).Should().BeTrue();
        var lostToken = holder.LeaseLostToken;
        lostToken.IsCancellationRequested.Should().BeFalse();

        (await holder.RenewOnlyAsync()).Should().BeFalse();

        holder.HasLease.Should().BeFalse();
        lostToken.IsCancellationRequested.Should().BeTrue();
        await store.Received(1).TryAcquireAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await store.Received(1).RenewAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task TryAcquireOrExtendAsync_WhenAlreadyHeldAndRenewFails_DoesNotSilentlyReacquire()
    {
        var store = Substitute.For<ILeaseStore>();
        store.TryAcquireAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.RenewAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);

        using var holder = new LeaseHolder(store, "test-lease", TimeSpan.FromSeconds(10));
        (await holder.TryAcquireOrExtendAsync()).Should().BeTrue();
        var lostToken = holder.LeaseLostToken;

        // Even though TryAcquireAsync would return true, extending a held lease must fail closed.
        (await holder.TryAcquireOrExtendAsync()).Should().BeFalse();

        holder.HasLease.Should().BeFalse();
        lostToken.IsCancellationRequested.Should().BeTrue();
        await store.Received(1).TryAcquireAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task MaintainAsync_WhenRenewReturnsFalse_MarksLostAndExitsWithoutReacquiring()
    {
        var store = Substitute.For<ILeaseStore>();
        store.TryAcquireAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.RenewAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);

        using var holder = new LeaseHolder(store, "test-lease", TimeSpan.FromSeconds(10));
        (await holder.TryAcquireAsync()).Should().BeTrue();
        var lostToken = holder.LeaseLostToken;

        await holder.MaintainAsync(TimeSpan.FromMilliseconds(15), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        holder.HasLease.Should().BeFalse();
        lostToken.IsCancellationRequested.Should().BeTrue();
        await store.Received(1).TryAcquireAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ReleaseAndDispose_ConcurrentWithLossCallback_DoesNotThrowObjectDisposedException()
    {
        var store = Substitute.For<ILeaseStore>();
        store.TryAcquireAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.RenewAsync(Arg.Any<LeaseClaim>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);

        using var holder = new LeaseHolder(store, "test-lease", TimeSpan.FromSeconds(10));
        (await holder.TryAcquireAsync()).Should().BeTrue();

        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowCallbackExit = new ManualResetEventSlim(false);
        using var registration = holder.LeaseLostToken.Register(() =>
        {
            callbackEntered.TrySetResult();
            allowCallbackExit.Wait(TimeSpan.FromSeconds(5));
        });

        var renewTask = Task.Run(() => holder.RenewOnlyAsync());
        await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Dispose while MarkLost is actively firing callbacks on the token source.
        var disposeAction = () => holder.Dispose();
        disposeAction.Should().NotThrow();

        allowCallbackExit.Set();
        (await renewTask.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeFalse();
    }

    [UnitTest]
    public async Task TryAcquireOrExtendAsync_AfterTransientRenewalFailure_RenewsOwnLeaseInsteadOfLockingOut()
    {
        var store = new NonReentrantLeaseStore();
        using var holder = new LeaseHolder(store, "feature-change-webhook", TimeSpan.FromMinutes(10));
        using var peer = new LeaseHolder(store, "feature-change-webhook", TimeSpan.FromMinutes(10));

        (await holder.TryAcquireOrExtendAsync()).Should().BeTrue();
        var firstLostToken = holder.LeaseLostToken;

        store.FailNextRenewal();
        (await holder.TryAcquireOrExtendAsync()).Should().BeFalse();
        holder.HasLease.Should().BeFalse();
        firstLostToken.IsCancellationRequested.Should().BeTrue();
        (await peer.TryAcquireOrExtendAsync()).Should().BeFalse("the lease is still owned in the store");

        (await holder.TryAcquireOrExtendAsync()).Should().BeTrue();
        holder.HasLease.Should().BeTrue();
        holder.LeaseLostToken.IsCancellationRequested.Should().BeFalse();
        store.TryAcquireCalls.Should().Be(2, "recovery renews the holder's own unexpired lease");
    }

    [UnitTest]
    public async Task TryAcquireOrExtendAsync_AfterRenewalFailureAndExpiry_AcquiresWhenFreeOrWaitsWhenTaken()
    {
        var store = new NonReentrantLeaseStore();
        using var holder = new LeaseHolder(store, "feature-change-webhook", TimeSpan.FromMinutes(10));
        using var peer = new LeaseHolder(store, "feature-change-webhook", TimeSpan.FromMinutes(10));

        (await holder.TryAcquireOrExtendAsync()).Should().BeTrue();
        store.FailNextRenewal();
        (await holder.TryAcquireOrExtendAsync()).Should().BeFalse();

        store.Expire("feature-change-webhook");
        (await peer.TryAcquireOrExtendAsync()).Should().BeTrue();
        (await holder.TryAcquireOrExtendAsync()).Should().BeFalse();

        store.Expire("feature-change-webhook");
        (await holder.TryAcquireOrExtendAsync()).Should().BeTrue();
        holder.HasLease.Should().BeTrue();
    }

    [UnitTest]
    public async Task ReleaseAsync_AfterTransientRenewalFailure_ReleasesLeaseForPeers()
    {
        var store = new NonReentrantLeaseStore();
        using var holder = new LeaseHolder(store, "feature-change-webhook", TimeSpan.FromMinutes(10));
        using var peer = new LeaseHolder(store, "feature-change-webhook", TimeSpan.FromMinutes(10));

        (await holder.TryAcquireOrExtendAsync()).Should().BeTrue();
        store.FailNextRenewal();
        (await holder.TryAcquireOrExtendAsync()).Should().BeFalse();

        await holder.ReleaseAsync();

        (await peer.TryAcquireOrExtendAsync()).Should().BeTrue();
    }

    private sealed class NonReentrantLeaseStore : ILeaseStore
    {
        private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);
        private int _failNextRenewal;
        private int _tryAcquireCalls;

        public int TryAcquireCalls => Volatile.Read(ref _tryAcquireCalls);

        public void FailNextRenewal() => Interlocked.Exchange(ref _failNextRenewal, 1);

        public void Expire(string leaseKey) => _owners.Remove(leaseKey);

        public Task<bool> TryAcquireAsync(LeaseClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _tryAcquireCalls);
            return Task.FromResult(_owners.TryAdd(claim.LeaseKey, claim.OwnerId));
        }

        public Task<bool> RenewAsync(LeaseClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _failNextRenewal, 0) == 1)
            {
                throw new IOException("Transient lease store error.");
            }

            return Task.FromResult(_owners.TryGetValue(claim.LeaseKey, out var owner) && owner == claim.OwnerId);
        }

        public Task ReleaseAsync(LeaseClaim claim, CancellationToken cancellationToken = default)
        {
            if (_owners.TryGetValue(claim.LeaseKey, out var owner) && owner == claim.OwnerId)
            {
                _owners.Remove(claim.LeaseKey);
            }

            return Task.CompletedTask;
        }
    }
}

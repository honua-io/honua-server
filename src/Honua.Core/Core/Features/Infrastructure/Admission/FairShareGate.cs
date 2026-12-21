// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Admission;

public readonly record struct FairShareWait(TimeSpan Timeout, int MaxWaiting);

// Concurrency gate over a fixed number of slots and, optionally, the bytes those slots reserve.
// Freed capacity goes to the waiter whose caller holds the fewest slots, oldest first.
public sealed class FairShareGate(int slots, long bytes = long.MaxValue)
{
    private readonly Lock _sync = new();
    private readonly FairShareLedger _slots = new();
    private readonly FairShareLedger _bytes = new();
    private readonly FairShareLedger _waitingCallers = new();
    private readonly LinkedList<Waiter> _waiting = [];

    public FairShareLease? TryEnter(long reservedBytes = 0)
    {
        var entry = new Entry(WorkCaller.Current, reservedBytes);
        lock (_sync)
        {
            return TryTake(entry) ? LeaseFor(entry) : null;
        }
    }

    // A fail-fast caller blocked on another resource can occupy a waiting position
    // only while it could start now. It must still acquire a slot before doing work.
    public FairShareLease? TryReserveWait(int maxWaiting)
    {
        var caller = WorkCaller.Current;
        lock (_sync)
        {
            if (!HasSlot(caller) || !HasWaitingRoom(caller, maxWaiting))
            {
                return null;
            }

            _waitingCallers.Take(caller, 1);
            return new FairShareLease(() => ReleaseWait(caller));
        }
    }

    private void ReleaseWait(WorkCaller? caller)
    {
        lock (_sync)
        {
            _waitingCallers.Return(caller, 1);
        }
    }

    // Optional buffers share the canvas budget, without a second concurrency slot.
    public FairShareLease? TryReserveBytes(long amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        var caller = WorkCaller.Current;
        lock (_sync)
        {
            if (_waiting.Count != 0 || !HasBytes(caller, amount))
            {
                return null;
            }

            _bytes.Take(caller, amount);
            return new FairShareLease(() => ReleaseBytes(caller, amount));
        }
    }

    private void ReleaseBytes(WorkCaller? caller, long amount)
    {
        lock (_sync)
        {
            _bytes.Return(caller, amount);
            AdmitWaiting();
        }
    }

    private bool HasSlot(WorkCaller? caller)
        => FairShare.Admits(caller, _slots.UsageFor(caller, slots), 1);

    private bool HasBytes(WorkCaller? caller, long amount)
        => amount <= bytes - _bytes.Used && FairShare.Admits(caller, _bytes.UsageFor(caller, bytes), amount);

    public async ValueTask<FairShareLease?> EnterAsync(
        long reservedBytes,
        FairShareWait wait,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var entry = new Entry(WorkCaller.Current, reservedBytes);
        Waiter waiter;
        lock (_sync)
        {
            if (TryTake(entry))
            {
                return LeaseFor(entry);
            }

            if (wait.Timeout <= TimeSpan.Zero || !FitsWhenIdle(entry) || !HasWaitingRoom(entry.Caller, wait.MaxWaiting))
            {
                return null;
            }

            waiter = new Waiter(entry);
            _waiting.AddLast(waiter);
            _waitingCallers.Take(entry.Caller, 1);
        }

        return await WaitForAdmissionAsync(waiter, wait.Timeout, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<FairShareLease?> WaitForAdmissionAsync(
        Waiter waiter,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            await waiter.Admitted.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return LeaseFor(waiter.Entry);
        }
        catch (TimeoutException)
        {
            return Withdraw(waiter) ? null : LeaseFor(waiter.Entry);
        }
        catch (OperationCanceledException)
        {
            if (!Withdraw(waiter))
            {
                Release(waiter.Entry);
            }

            throw;
        }
    }

    private FairShareLease LeaseFor(Entry entry) => new(() => Release(entry));

    private bool TryTake(Entry entry)
    {
        if (!HasSlot(entry.Caller) || !HasBytes(entry.Caller, entry.Bytes))
        {
            return false;
        }

        _slots.Take(entry.Caller, 1);
        _bytes.Take(entry.Caller, entry.Bytes);
        return true;
    }

    private bool FitsWhenIdle(Entry entry)
        => FairShare.Admits(entry.Caller, new FairShareUsage { Capacity = slots }, 1)
            && FairShare.Admits(entry.Caller, new FairShareUsage { Capacity = bytes }, entry.Bytes);

    // The waiting room is shared the same way as the slots behind it.
    private bool HasWaitingRoom(WorkCaller? caller, int maxWaiting)
        => FairShare.Admits(caller, _waitingCallers.UsageFor(caller, maxWaiting), 1);

    private bool Dequeue(Waiter waiter)
    {
        if (!_waiting.Remove(waiter))
        {
            return false;
        }

        _waitingCallers.Return(waiter.Entry.Caller, 1);
        return true;
    }

    // False when capacity was granted while the wait was ending; the caller then owns it.
    private bool Withdraw(Waiter waiter)
    {
        lock (_sync)
        {
            return Dequeue(waiter);
        }
    }

    private void Release(Entry entry)
    {
        lock (_sync)
        {
            _slots.Return(entry.Caller, 1);
            _bytes.Return(entry.Caller, entry.Bytes);
            AdmitWaiting();
        }
    }

    private void AdmitWaiting()
    {
        foreach (var waiter in _waiting.OrderBy(waiter => _slots.HeldBy(waiter.Entry.Caller)).ToArray())
        {
            if (TryTake(waiter.Entry))
            {
                Dequeue(waiter);
                waiter.Admitted.SetResult();
            }
        }
    }

    private readonly record struct Entry(WorkCaller? Caller, long Bytes);

    private sealed class Waiter(Entry entry)
    {
        public Entry Entry { get; } = entry;

        public TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

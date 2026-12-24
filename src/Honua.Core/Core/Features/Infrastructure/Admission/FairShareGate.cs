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
        LinkedListNode<Waiter> node;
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

            node = _waiting.AddLast(new Waiter(entry));
            _waitingCallers.Take(entry.Caller, 1);
        }

        return await WaitForAdmissionAsync(node, wait.Timeout, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<FairShareLease?> WaitForAdmissionAsync(
        LinkedListNode<Waiter> node,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var waiter = node.Value;
        try
        {
            await waiter.Admitted.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return LeaseFor(waiter.Entry);
        }
        catch (TimeoutException)
        {
            return Withdraw(node) ? null : LeaseFor(waiter.Entry);
        }
        catch (OperationCanceledException)
        {
            if (!Withdraw(node))
            {
                Release(waiter.Entry);
            }

            throw;
        }
    }

    private FairShareLease LeaseFor(Entry entry) => new(() => Release(entry));

    private bool CanTake(Entry entry) => HasSlot(entry.Caller) && HasBytes(entry.Caller, entry.Bytes);

    private bool TryTake(Entry entry)
    {
        if (!CanTake(entry))
        {
            return false;
        }

        Take(entry);
        return true;
    }

    private void Take(Entry entry)
    {
        _slots.Take(entry.Caller, 1);
        _bytes.Take(entry.Caller, entry.Bytes);
    }

    private bool FitsWhenIdle(Entry entry)
        => FairShare.Admits(entry.Caller, new FairShareUsage { Capacity = slots }, 1)
            && FairShare.Admits(entry.Caller, new FairShareUsage { Capacity = bytes }, entry.Bytes);

    // The waiting room is shared the same way as the slots behind it.
    private bool HasWaitingRoom(WorkCaller? caller, int maxWaiting)
        => FairShare.Admits(caller, _waitingCallers.UsageFor(caller, maxWaiting), 1);

    private void Dequeue(LinkedListNode<Waiter> node)
    {
        _waiting.Remove(node);
        _waitingCallers.Return(node.Value.Entry.Caller, 1);
    }

    // False when capacity was granted while the wait was ending; the caller then owns it.
    private bool Withdraw(LinkedListNode<Waiter> node)
    {
        lock (_sync)
        {
            if (node.List is null)
            {
                return false;
            }

            Dequeue(node);
            return true;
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
        // One canvas can free enough bytes for several renders. Each grant changes the ranking.
        while (_slots.Used < slots && NextEligibleWaiter() is { } next)
        {
            Take(next.Value.Entry);
            Dequeue(next);
            next.Value.Admitted.SetResult();
        }
    }

    private LinkedListNode<Waiter>? NextEligibleWaiter()
    {
        LinkedListNode<Waiter>? best = null;
        var fewest = long.MaxValue;
        for (var node = _waiting.First; node is not null; node = node.Next)
        {
            var entry = node.Value.Entry;
            var held = _slots.HeldBy(entry.Caller);
            if (held >= fewest || !CanTake(entry))
            {
                continue;
            }

            best = node;
            fewest = held;
            if (held == 0)
            {
                break;
            }
        }

        return best;
    }

    private readonly record struct Entry(WorkCaller? Caller, long Bytes);

    private sealed class Waiter(Entry entry)
    {
        public Entry Entry { get; } = entry;

        public TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

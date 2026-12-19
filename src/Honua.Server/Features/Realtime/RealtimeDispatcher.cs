// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Threading.Channels;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Realtime;

internal readonly record struct RealtimeReadAfter(
    string Family,
    long After,
    IReadOnlyCollection<string>? ScopeKeys,
    int Limit);

// Follows the realtime log for this task and hands each new event to this task's subscriptions
// (specification section 6.1). One probe reads every family's head; every family with
// subscriptions and a head ahead of its dispatched position is read in batches, in order.
// Dispatch never waits for a subscriber: a full channel closes that subscription. Families kept
// outside the log (features) are read through their IRealtimeFamilySource.
internal sealed partial class RealtimeDispatcher(
    PostgresRealtimeEventLog log,
    IEnumerable<IRealtimeFamilySource> sources,
    IOptions<RealtimeOptions> options,
    ILogger<RealtimeDispatcher> logger) : IRealtimeWakeSignal
{
    // Consumes security and catalog events on every task, before data families are dispatched.
    internal LiveStreamSecurityRegistry? Security { get; init; }

    private readonly Dictionary<string, IRealtimeFamilySource> _sources =
        sources.ToDictionary(source => source.Family.Name, StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _dispatched = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RealtimeSubscription[]> _subscriptions = new(StringComparer.Ordinal);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private bool _initialized;

    public RealtimeOptions Options => options.Value;

    // Sequences of a logged family have no gaps except those retention leaves; a source's may.
    public bool IsContiguous(string family) => !_sources.ContainsKey(family);

    public Task<IReadOnlyList<RealtimeEvent>> ReadAfterAsync(
        RealtimeReadAfter request,
        CancellationToken cancellationToken)
        => _sources.TryGetValue(request.Family, out var source)
            ? source.ReadAfterAsync(request.After, request.ScopeKeys, request.Limit, cancellationToken)
            : log.ReadAfterAsync(new(request.Family, request.After, request.Limit, request.ScopeKeys), cancellationToken);


    public Task<RealtimeLogWindow> ReadWindowAsync(string family, CancellationToken cancellationToken)
        => _sources.TryGetValue(family, out var source)
            ? source.ReadWindowAsync(cancellationToken)
            : log.ReadWindowAsync(family, cancellationToken);

    // Asks for a probe as soon as possible; any number of calls before it runs coalesce.
    public void Wake() => _wake.Writer.TryWrite(true);

    // True when woken, false when the interval passed first.
    public async Task<bool> WaitForWakeAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(interval);
        try
        {
            await _wake.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    // Drops wake-ups that arrived while a probe was pending, so they do not cause a second probe.
    public void DrainWakeups()
    {
        while (_wake.Reader.TryRead(out _))
        {
            // Each successful read discards one pending wake-up; the loop ends when none remain.
        }
    }

    public IRealtimeSubscription Subscribe(RealtimeSubscriptionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Writer);
        if (request.Family.Name == RealtimeLogFamilies.Security
            || (!RealtimeLogFamilies.Logged.Contains(request.Family.Name, StringComparer.Ordinal)
            && !_sources.ContainsKey(request.Family.Name)))
        {
            throw new NotSupportedException($"The realtime log does not carry the '{request.Family.Name}' family.");
        }

        var subscription = new RealtimeSubscription(this, request);
        lock (_gate)
        {
            _subscriptions[request.Family.Name] = _subscriptions.TryGetValue(request.Family.Name, out var current)
                ? [.. current, subscription]
                : [subscription];
        }

        subscription.Start();
        Wake();
        return subscription;
    }

    // Sets every family's dispatched position to its head, so live subscribers never see history.
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var heads = await ReadHeadsAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<string, RealtimeSubscription[]> early;
        lock (_gate)
        {
            early = new Dictionary<string, RealtimeSubscription[]>(_subscriptions, StringComparer.Ordinal);
        }

        // A subscription that went live before this task first probed must not miss what committed
        // in between, so dispatch starts no later than its position. Positions are read outside
        // _gate: a subscription takes its own lock before the dispatcher's, never after.
        // A subscription that has not yet read its starting window reads the table after these heads,
        // so it needs nothing from dispatch before them.
        var starts = heads.ToDictionary(
            entry => entry.Key,
            entry => early.TryGetValue(entry.Key, out var subscribers)
                ? subscribers.Where(subscription => subscription.IsPositioned)
                    .Select(subscription => subscription.Position)
                    .Append(entry.Value)
                    .Min()
                : entry.Value,
            StringComparer.Ordinal);
        if (Security is not null)
        {
            await Security.RefreshAsync(null, cancellationToken).ConfigureAwait(false);
        }

        lock (_gate)
        {
            foreach (var (family, start) in starts)
            {
                _dispatched[family] = start;
            }

            _initialized = true;
        }
    }

    // One probe and the reads it calls for. Returns the number of events handed to subscriptions.
    public async Task<int> DispatchOnceAsync(CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var heads = await ReadHeadsAsync(cancellationToken).ConfigureAwait(false);
            var delivered = 0;
            foreach (var (family, head) in heads.OrderBy(entry => InternalPriority(entry.Key)))
            {
                delivered += await DispatchFamilyAsync(family, head, cancellationToken).ConfigureAwait(false);
            }

            Security?.AttachConsumer();
            return delivered;
        }
        catch
        {
            // Streams fall back to their own credential check until a probe succeeds again.
            Security?.DetachConsumer();
            throw;
        }
    }

    private async Task<int> DispatchFamilyAsync(string family, long head, CancellationToken cancellationToken)
    {
        var delivered = 0;
        var internalFamily = ConsumesSecurity(family);
        var dispatched = GetDispatchStart(family, head);
        var currentHead = head;
        RecordPosition(family, head, dispatched);
        RealtimeMetrics.DispatchLagEvents.Record(Math.Max(0, head - dispatched), new KeyValuePair<string, object?>("family", family));
        while (dispatched < currentHead)
        {
            var read = await ReadAfterAsync(new(family, dispatched, null, options.Value.ReadBatchSize), cancellationToken)
                .ConfigureAwait(false);
            var batch = read.TakeWhile(row => row.Sequence <= head).ToArray();
            var subscribers = GetSubscribers(family);

            var (gapHead, skipRest) = await CheckRetentionGapAsync(
                new(family, batch, subscribers) { ProbedHead = head, Dispatched = dispatched },
                cancellationToken).ConfigureAwait(false);
            currentHead = gapHead ?? currentHead;
            if (skipRest)
            {
                // Appends after the empty read belong to the next probe.
                dispatched = head;
                break;
            }

            RealtimeMetrics.DispatchLagSeconds.Record(
                Math.Max(0, (DateTimeOffset.UtcNow - batch[0].CreatedAt).TotalSeconds),
                new KeyValuePair<string, object?>("family", family));
            await DeliverBatchAsync(new(batch, subscribers, currentHead) { RefreshesSecurity = internalFamily }, cancellationToken)
                .ConfigureAwait(false);

            delivered += batch.Length;
            dispatched = batch[^1].Sequence;
        }

        CompleteDispatch(family, currentHead, dispatched);
        return delivered;
    }

    private void CompleteDispatch(string family, long currentHead, long dispatched)
    {
        lock (_gate)
        {
            _dispatched[family] = Math.Max(_dispatched.GetValueOrDefault(family), dispatched);
        }
        RecordPosition(family, currentHead, dispatched);
    }

    private static void RecordPosition(string family, long head, long dispatched)
    {
        var tag = new KeyValuePair<string, object?>("family", family);
        RealtimeMetrics.LogHead.Record(head, tag);
        RealtimeMetrics.DispatchPosition.Record(dispatched, tag);
    }

    private RealtimeSubscription[] GetSubscribers(string family)
    {
        lock (_gate)
        {
            return _subscriptions.GetValueOrDefault(family) ?? [];
        }
    }

    private long GetDispatchStart(string family, long head)
    {
        long dispatched;
        lock (_gate)
        {
            dispatched = _dispatched.GetValueOrDefault(family, head);
            var subscribers = _subscriptions.GetValueOrDefault(family) ?? [];
            if (head <= dispatched || (subscribers.Length == 0 && !ConsumesSecurity(family)))
            {
                // Nobody here listens, so nothing is read; a later subscriber replays from the table.
                _dispatched[family] = Math.Max(dispatched, head);
                return head;
            }
        }

        return dispatched;
    }

    private sealed record RetentionGap(string Family, IReadOnlyList<RealtimeEvent> Batch, RealtimeSubscription[] Subscribers)
    {
        public required long ProbedHead { get; init; }
        public required long Dispatched { get; init; }
        public bool UseWindowOldest { get; init; }
    }

    private async Task<(long? Head, bool SkipRest)> CheckRetentionGapAsync(
        RetentionGap gap, CancellationToken cancellationToken)
    {
        if (gap.Batch.Count > 0 && gap.Batch[0].Sequence == gap.Dispatched + 1)
        {
            return (null, false);
        }

        if (IsContiguous(gap.Family))
        {
            var newHead = await DeliverRetentionGapAsync(gap, null, cancellationToken).ConfigureAwait(false);
            return (newHead, gap.Batch.Count == 0);
        }

        // Non-contiguous sources allow rollback/branch gaps, so only the retention window proves loss.
        var window = await ReadWindowAsync(gap.Family, cancellationToken).ConfigureAwait(false);
        if (window.Oldest > gap.Dispatched + 1 && gap.Dispatched < window.Head)
        {
            var newHead = await DeliverRetentionGapAsync(
                gap with { UseWindowOldest = true }, window, cancellationToken).ConfigureAwait(false);
            return (newHead, gap.Batch.Count == 0);
        }

        return (null, gap.Batch.Count == 0);
    }

    private async Task<long> DeliverRetentionGapAsync(
        RetentionGap gap, RealtimeLogWindow? knownWindow, CancellationToken cancellationToken)
    {
        if (ConsumesSecurity(gap.Family))
        {
            // Swept security events cannot be replayed, so every stream is re-evaluated.
            await Security!.RefreshAsync(null, cancellationToken).ConfigureAwait(false);
        }

        var window = knownWindow ?? await ReadWindowAsync(gap.Family, cancellationToken).ConfigureAwait(false);
        var head = Math.Min(gap.ProbedHead, window.Head);
        var firstAfterGap = gap.UseWindowOldest || gap.Batch.Count == 0 ? window.Oldest : gap.Batch[0].Sequence;
        foreach (var subscriber in gap.Subscribers)
        {
            subscriber.DeliverGap(firstAfterGap, window.Head);
        }

        return head;
    }

    private sealed record DispatchBatch(
        IReadOnlyList<RealtimeEvent> Batch, RealtimeSubscription[] Subscribers, long Head)
    {
        public bool RefreshesSecurity { get; init; }
    }

    // A batch of security or catalog events refreshes the affected streams before any of it, or any
    // later event, is delivered.
    private async Task DeliverBatchAsync(DispatchBatch delivery, CancellationToken cancellationToken)
    {
        if (delivery.RefreshesSecurity)
        {
            await RefreshSecurityBatchAsync(delivery.Batch, cancellationToken).ConfigureAwait(false);
        }

        foreach (var realtimeEvent in delivery.Batch)
        {
            foreach (var subscriber in delivery.Subscribers)
            {
                subscriber.Deliver(realtimeEvent, delivery.Head);
            }
        }
    }

    // The head of every logged family and of every source.
    private async Task<IReadOnlyDictionary<string, long>> ReadHeadsAsync(CancellationToken cancellationToken)
    {
        // Capture external data before the logged security barrier. A revocation
        // committed before any captured edit is then visible in the later log read.
        var heads = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (family, source) in _sources)
        {
            heads[family] = await source.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
        }

        var logged = await log.ReadHeadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (family, head) in logged)
        {
            heads[family] = head;
        }

        return heads;
    }

    internal void Remove(RealtimeSubscription subscription)
    {
        lock (_gate)
        {
            var family = subscription.Family.Name;
            if (_subscriptions.TryGetValue(family, out var current))
            {
                var remaining = current.Where(existing => !ReferenceEquals(existing, subscription)).ToArray();
                if (remaining.Length == 0)
                {
                    _subscriptions.Remove(family);
                }
                else
                {
                    _subscriptions[family] = remaining;
                }
            }
        }
    }

    internal int SubscriberCount(string family)
    {
        lock (_gate)
        {
            return _subscriptions.GetValueOrDefault(family)?.Length ?? 0;
        }
    }

    internal void LogSubscriptionFailed(Exception exception, string family) => LogSubscriptionFailure(logger, family, exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A realtime subscription to {Family} failed and was closed.")]
    private static partial void LogSubscriptionFailure(ILogger logger, string family, Exception exception);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Realtime;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Streaming;

internal sealed partial class FeatureStreamSessionManager
{
    private sealed partial class SessionEntry
    {
        private long _lastQueuedCursor;
        private long _drainGraceRemaining;
        private long _subscriptionGenerationCounter;
        private readonly Queue<string> _recentEventIds = new();
        private readonly HashSet<string> _recentEventIdSet = new(StringComparer.Ordinal);
        private readonly object _recentEventLock = new();
        private readonly Dictionary<string, SubscriptionState> _subscriptions = new(StringComparer.Ordinal);
        private readonly object _subscriptionLock = new();

        public SessionEntry(
            Guid id,
            Channel<FeatureStreamMessage> channel,
            CancellationTokenSource cts,
            DateTimeOffset connectedAt,
            string? clientLabel,
            string transport,
            StreamSubscriptionFilter? subscriptionFilter = null,
            bool addDefaultSubscription = true,
            string admissionPartition = "anonymous")
        {
            Id = id;
            Channel = channel;
            Cts = cts;
            ConnectedAt = connectedAt;
            ClientLabel = clientLabel;
            Transport = transport;
            AdmissionPartition = admissionPartition;
            if (addDefaultSubscription)
            {
                var generation = ++_subscriptionGenerationCounter;
                _subscriptions[FeatureStreamSessionManager.DefaultSubscriptionId] =
                    new SubscriptionState(subscriptionFilter, Paused: false, Generation: generation, LastPolledCursor: 0);
                DefaultSubscriptionGeneration = generation;
            }
        }

        private sealed record SubscriptionState(
            StreamSubscriptionFilter? Filter,
            bool Paused,
            long Generation,
            long LastPolledCursor,
            long NextSequence = 0)
        {
            public FeatureStreamDeliveredCursorWindow DeliveredWindow { get; } = new(LastPolledCursor);

            public TaskCompletionSource Retired { get; } = CreateRetirement(Filter);

            private static TaskCompletionSource CreateRetirement(StreamSubscriptionFilter? filter)
            {
                var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (filter is { SubscriberSecurity: { } security })
                {
                    security.BindLifetime(retired.Task);
                }
                return retired;
            }
        }

        public long DefaultSubscriptionGeneration { get; }

        public Guid Id { get; }
        public Channel<FeatureStreamMessage> Channel { get; }
        public CancellationTokenSource Cts { get; }
        public DateTimeOffset ConnectedAt { get; }
        public string? ClientLabel { get; }
        public string Transport { get; }
        public string AdmissionPartition { get; }
        public IRealtimeStreamSession? Lifecycle { get; set; }
        public bool HasSubscriptions
        {
            get
            {
                lock (_subscriptionLock)
                {
                    return _subscriptions.Count > 0;
                }
            }
        }

        public bool HasFilter
        {
            get
            {
                lock (_subscriptionLock)
                {
                    return _subscriptions.Values.Any(state => state.Filter is not null);
                }
            }
        }

        public string? FilterSummary
        {
            get
            {
                lock (_subscriptionLock)
                {
                    return string.Join("; ", _subscriptions.Select(s =>
                        s.Value.Filter is null ? $"{s.Key}: all" : $"{s.Key}: {s.Value.Filter.Summary}"));
                }
            }
        }

        public StreamSubscriptionFilter? FirstStreamSubscriptionFilter
        {
            get
            {
                lock (_subscriptionLock)
                {
                    return _subscriptions.Values
                        .Select(state => state.Filter)
                        .OfType<StreamSubscriptionFilter>()
                        .FirstOrDefault();
                }
            }
        }

        public readonly record struct SubscriptionGeneration(string SubscriptionId, long Generation);

        public readonly record struct SubscriberSecuritySnapshot(
            SubscriptionGeneration Key, StreamSubscriberSecurity Security, Task Retired);

        // Periodic refresh covers only subscriptions that no event stream refreshes.
        public SubscriberSecuritySnapshot[] GetRefreshableSubscriberSecurities()
            => SnapshotSubscriberSecurities(static security => security.IsRefreshable);

        public SubscriberSecuritySnapshot[] GetSubscriberSecurities()
            => SnapshotSubscriberSecurities(static _ => true);

        private SubscriberSecuritySnapshot[] SnapshotSubscriberSecurities(Func<StreamSubscriberSecurity, bool> include)
        {
            lock (_subscriptionLock)
            {
                return _subscriptions
                    .Where(pair => pair.Value.Filter is StreamSubscriptionFilter { SubscriberSecurity: { } security }
                        && include(security))
                    .Select(pair => new SubscriberSecuritySnapshot(new(pair.Key, pair.Value.Generation),
                        ((StreamSubscriptionFilter)pair.Value.Filter!).SubscriberSecurity!, pair.Value.Retired.Task))
                    .ToArray();
            }
        }

        public bool IsCurrentSubscription(SubscriberSecuritySnapshot subscription)
        {
            lock (_subscriptionLock)
            {
                return _subscriptions.TryGetValue(subscription.Key.SubscriptionId, out var state)
                    && state.Generation == subscription.Key.Generation;
            }
        }

        public volatile bool DrainStarted;
        public long LastQueuedCursor => Interlocked.Read(ref _lastQueuedCursor);

        public void UpdateLastQueuedCursor(long cursor)
        {
            Interlocked.Exchange(ref _lastQueuedCursor, cursor);
        }

        private long _consideredThrough;

        // The highest generation offered to this session by a live broadcast.
        public long ConsideredThrough => Interlocked.Read(ref _consideredThrough);

        public void MarkConsidered(long cursor) => InterlockedMax(ref _consideredThrough, cursor);

        private RelayAttachment? _pollRelay;
        private long _relayReadFloor;

        public long GetRelayReadFloor(RelayAttachment relay, long position)
        {
            lock (_subscriptionLock)
            {
                if (!ReferenceEquals(_pollRelay, relay))
                {
                    _pollRelay = relay;
                    _relayReadFloor = position;
                }

                return _relayReadFloor;
            }
        }

        private long _storeReadRequiredThrough;

        // The highest generation dropped from this session's channel while it stayed open.
        public long StoreReadRequiredThrough => Interlocked.Read(ref _storeReadRequiredThrough);

        public void RequireStoreRead(long cursor) => InterlockedMax(ref _storeReadRequiredThrough, cursor);

        public bool AnyRejectedByRoutability(FeatureStreamEnvelope envelope)
        {
            lock (_subscriptionLock)
            {
                foreach (var state in _subscriptions.Values)
                {
                    if (!state.Paused && state.Filter is StreamSubscriptionFilter filter && filter.RejectedByRoutability(envelope))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public void SetDrainGrace(long count)
        {
            Interlocked.Exchange(ref _drainGraceRemaining, count);
        }

        public bool TryConsumeDrainGrace()
        {
            return Interlocked.Decrement(ref _drainGraceRemaining) >= 0;
        }

        public bool TryRememberEvent(string eventId)
        {
            lock (_recentEventLock)
            {
                return TryRememberEventLocked(eventId);
            }
        }

        private bool TryRememberEventLocked(string eventId)
        {
            if (!_recentEventIdSet.Add(eventId))
            {
                return false;
            }

            _recentEventIds.Enqueue(eventId);
            while (_recentEventIds.Count > RecentEventIdCapacity &&
                   _recentEventIds.TryDequeue(out var expired))
            {
                _recentEventIdSet.Remove(expired);
            }

            return true;
        }
    }
}

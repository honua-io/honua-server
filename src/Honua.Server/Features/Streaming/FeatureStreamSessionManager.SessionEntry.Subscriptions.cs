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
        public bool TryAddSubscription(
            string subscriptionId,
            StreamSubscriptionFilter? filter,
            bool paused,
            int maxSubscriptions,
            out long generation)
        {
            lock (_subscriptionLock)
            {
                // Replacing an existing id keeps the count flat — only count new ids
                // against the cap so a paused-then-resubscribe handshake on the same
                // id remains stable.
                if (!_subscriptions.ContainsKey(subscriptionId) && _subscriptions.Count >= maxSubscriptions)
                {
                    generation = 0;
                    return false;
                }

                if (_subscriptions.TryGetValue(subscriptionId, out var previous))
                {
                    previous.Retired.TrySetResult();
                }
                generation = ++_subscriptionGenerationCounter;
                _subscriptions[subscriptionId] = new SubscriptionState(filter, paused, generation, LastPolledCursor: 0);
                return true;
            }
        }

        public bool SetSubscriptionPaused(string subscriptionId, bool paused)
        {
            lock (_subscriptionLock)
            {
                if (!_subscriptions.TryGetValue(subscriptionId, out var current))
                {
                    return false;
                }

                _subscriptions[subscriptionId] = current with { Paused = paused };
                return true;
            }
        }

        public bool RemoveSubscription(string subscriptionId)
        {
            lock (_subscriptionLock)
            {
                if (!_subscriptions.Remove(subscriptionId, out var removed))
                {
                    return false;
                }
                removed.Retired.TrySetResult();
                return true;
            }
        }

        // A replaced generation drops the queued frame without claiming delivery, so a later replay can still deliver it.
        public SubscriptionDeliveryClaim TryClaimSubscriptionDelivery(string subscriptionId, long generation, string eventId)
        {
            lock (_subscriptionLock)
            {
                if (!_subscriptions.TryGetValue(subscriptionId, out var state) ||
                    state.Generation != generation)
                {
                    return SubscriptionDeliveryClaim.StaleGeneration;
                }

                lock (_recentEventLock)
                {
                    var deliveryKey = string.Concat(
                        eventId,
                        ":",
                        subscriptionId,
                        ":",
                        generation.ToString(CultureInfo.InvariantCulture));
                    return TryRememberEventLocked(deliveryKey)
                        ? SubscriptionDeliveryClaim.Claimed
                        : SubscriptionDeliveryClaim.AlreadyDelivered;
                }
            }
        }

        // The sequence is assigned at send time, so a frame that is filtered or fenced does not burn a number.
        public bool TryNextSubscriptionSequence(string subscriptionId, long generation, out long sequence)
        {
            lock (_subscriptionLock)
            {
                if (!_subscriptions.TryGetValue(subscriptionId, out var current) ||
                    (generation > 0 && current.Generation != generation))
                {
                    sequence = -1;
                    return false;
                }

                sequence = current.NextSequence;
                _subscriptions[subscriptionId] = current with { NextSequence = sequence + 1 };
                return true;
            }
        }

        public FeatureStreamEnvelope? PrepareSubscriptionDelivery(
            string subscriptionId, long generation, FeatureStreamEnvelope envelope)
        {
            lock (_subscriptionLock)
            {
                if (!_subscriptions.TryGetValue(subscriptionId, out var current) ||
                    (generation > 0 && current.Generation != generation))
                {
                    return null;
                }

                var authorized = current.Filter is null ? envelope : current.Filter.PrepareDelivery(envelope);
                if (authorized is null)
                {
                    if (current.Filter is not null)
                    {
                        Lifecycle?.RecordAuthorizationFilter();
                    }
                    return null;
                }

                _subscriptions[subscriptionId] = current with { NextSequence = current.NextSequence + 1 };
                return authorized with { Sequence = current.NextSequence };
            }
        }

        public PollableSubscription[] GetActivePollableSubscriptions()
        {
            lock (_subscriptionLock)
            {
                if (_subscriptions.Count == 0)
                {
                    return [];
                }

                var snapshot = new List<PollableSubscription>(_subscriptions.Count);
                foreach (var (subscriptionId, state) in _subscriptions)
                {
                    if (state.Paused)
                    {
                        continue;
                    }

                    if (string.Equals(subscriptionId, FeatureStreamSessionManager.DefaultSubscriptionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    snapshot.Add(new PollableSubscription(
                        subscriptionId,
                        state.Generation,
                        state.Filter,
                        state.LastPolledCursor,
                        state.DeliveredWindow));
                }

                return snapshot.ToArray();
            }
        }

        public bool TryAdvanceSubscriptionPollCursor(string subscriptionId, long generation, long cursor)
        {
            lock (_subscriptionLock)
            {
                if (!_subscriptions.TryGetValue(subscriptionId, out var current) ||
                    current.Generation != generation)
                {
                    return false;
                }

                current.DeliveredWindow.AdvanceFloor(cursor);
                if (cursor <= current.LastPolledCursor)
                {
                    return false;
                }

                _subscriptions[subscriptionId] = current with { LastPolledCursor = cursor };
                return true;
            }
        }

        public FeatureStreamDeliveredCursorWindow? GetDeliveredWindow(string subscriptionId, long generation)
        {
            lock (_subscriptionLock)
            {
                return _subscriptions.TryGetValue(subscriptionId, out var current) && current.Generation == generation
                    ? current.DeliveredWindow
                    : null;
            }
        }

        public bool TryMarkSubscriptionLiveDelivered(string subscriptionId, long generation, long cursor)
        {
            if (GetDeliveredWindow(subscriptionId, generation) is not { } window)
            {
                return false;
            }

            window.MarkDelivered(cursor);
            return true;
        }

        public bool IsSubscriptionCursorHandled(string subscriptionId, long generation, long cursor)
            => GetDeliveredWindow(subscriptionId, generation)?.IsHandled(cursor) ?? false;

        public SubscriptionMatch[] GetMatchingSubscriptions(
            FeatureStreamEnvelope envelope,
            double[]? geometryEnvelope,
            string? propertiesJson,
            ref IReadOnlyDictionary<string, JsonElement>? parsedProperties,
            ref bool propertiesParsed)
        {
            KeyValuePair<string, SubscriptionState>[] subscriptions;
            lock (_subscriptionLock)
            {
                if (_subscriptions.Count == 0)
                {
                    return [];
                }

                subscriptions = _subscriptions.ToArray();
            }

            var matches = new List<SubscriptionMatch>(subscriptions.Length);
            foreach (var (subscriptionId, state) in subscriptions)
            {
                // Paused subscriptions still exist (so the writer-task drain knows about them),
                // but the live broadcaster must not queue events while replay is delivering
                // the same cursor range directly through the per-subscription replay path.
                if (state.Paused)
                {
                    continue;
                }

                if (state.Filter is null)
                {
                    matches.Add(new SubscriptionMatch(subscriptionId, state.Generation));
                    continue;
                }

                bool matched;
                try
                {
                    matched = state.Filter is StreamSubscriptionFilter streamFilter
                        ? streamFilter.Matches(
                            envelope,
                            geometryEnvelope,
                            propertiesJson,
                            ref parsedProperties,
                            ref propertiesParsed)
                        : state.Filter.Matches(envelope, geometryEnvelope, propertiesJson);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Isolate filter evaluation failures to this subscription so one malformed
                    // temporal/attribute payload cannot poison broadcast delivery to other sessions.
                    matched = false;
                }

                if (matched)
                {
                    matches.Add(new SubscriptionMatch(subscriptionId, state.Generation,
                        state.Filter is StreamSubscriptionFilter securedFilter ? securedFilter.Project(envelope) : envelope));
                }
            }

            return matches.ToArray();
        }
    }
}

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
    // The caller must pin the generation, and live fan-out waits until replay finishes so the two do not interleave.
    public AddSubscriptionOutcome TryAddSubscription(Guid sessionId, string subscriptionId, StreamSubscriptionFilter? filter, bool paused = false)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            return new AddSubscriptionOutcome(AddSubscriptionResult.SessionGone, 0);
        }

        return entry.TryAddSubscription(subscriptionId, filter, paused, _options.Value.MaxSubscriptionsPerSession, out var generation)
            ? new AddSubscriptionOutcome(AddSubscriptionResult.Added, generation)
            : new AddSubscriptionOutcome(AddSubscriptionResult.LimitReached, 0);
    }

    public long GetDefaultSubscriptionGeneration(Guid sessionId)
        => _sessions.TryGetValue(sessionId, out var entry) ? entry.DefaultSubscriptionGeneration : 0;

    public bool TryUnpauseSubscription(Guid sessionId, string subscriptionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            return false;
        }

        return entry.SetSubscriptionPaused(subscriptionId, paused: false);
    }

    public bool TryRememberSubscriptionDelivery(Guid sessionId, string subscriptionId, string eventId)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            return false;
        }

        return entry.TryRememberEvent(string.Concat(eventId, ":", subscriptionId));
    }

    // A replaced subscription drops the queued frame without claiming delivery, so a later replay can still deliver it.
    public SubscriptionDeliveryClaim TryClaimSubscriptionDelivery(Guid sessionId, string subscriptionId, long generation, string eventId)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            return SubscriptionDeliveryClaim.StaleGeneration;
        }

        return entry.TryClaimSubscriptionDelivery(subscriptionId, generation, eventId);
    }

    public PollableSubscription[] GetActivePollableSubscriptions(Guid sessionId)
    {
        return _sessions.TryGetValue(sessionId, out var entry)
            ? entry.GetActivePollableSubscriptions()
            : [];
    }

    public bool TryAdvanceSubscriptionPollCursor(Guid sessionId, string subscriptionId, long generation, long cursor)
    {
        return _sessions.TryGetValue(sessionId, out var entry)
            && entry.TryAdvanceSubscriptionPollCursor(subscriptionId, generation, cursor);
    }

    public FeatureStreamDeliveredCursorWindow? GetDeliveredWindow(Guid sessionId, string subscriptionId, long generation)
        => _sessions.TryGetValue(sessionId, out var entry) ? entry.GetDeliveredWindow(subscriptionId, generation) : null;

    public bool TryMarkSubscriptionLiveDelivered(Guid sessionId, string subscriptionId, long generation, long cursor)
    {
        return _sessions.TryGetValue(sessionId, out var entry)
            && entry.TryMarkSubscriptionLiveDelivered(subscriptionId, generation, cursor);
    }

    public bool IsSubscriptionCursorHandled(Guid sessionId, string subscriptionId, long generation, long cursor)
    {
        return _sessions.TryGetValue(sessionId, out var entry)
            && entry.IsSubscriptionCursorHandled(subscriptionId, generation, cursor);
    }

    // The sequence is allocated immediately before the write so a filtered cursor does not burn a number.
    public long NextSubscriptionSequence(Guid sessionId, string subscriptionId, long generation = 0)
    {
        return _sessions.TryGetValue(sessionId, out var entry)
            && entry.TryNextSubscriptionSequence(subscriptionId, generation, out var sequence)
            ? sequence
            : -1;
    }

    public FeatureStreamEnvelope? PrepareSubscriptionDelivery(
        Guid sessionId, string subscriptionId, long generation, FeatureStreamEnvelope envelope)
        => _sessions.TryGetValue(sessionId, out var entry)
            ? entry.PrepareSubscriptionDelivery(subscriptionId, generation, envelope)
            : null;

    public bool TryRemoveSubscription(Guid sessionId, string subscriptionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            return false;
        }

        return entry.RemoveSubscription(subscriptionId);
    }

    public bool DisconnectSession(Guid sessionId)
        => TryRemoveSession(sessionId, FeatureStreamDisconnectReason.AdminDisconnect);

    public IReadOnlyList<FeatureStreamSessionInfo> GetSessions()
    {
        return _sessions.Select(kvp =>
        {
            var streamFilter = kvp.Value.FirstStreamSubscriptionFilter;
            return new FeatureStreamSessionInfo(
                kvp.Key,
                kvp.Value.ConnectedAt,
                kvp.Value.ClientLabel,
                kvp.Value.Transport,
                kvp.Value.LastQueuedCursor,
                kvp.Value.HasFilter,
                kvp.Value.FilterSummary,
                streamFilter?.ServiceId,
                streamFilter?.LayerIds?.ToArray());
        }).ToArray();
    }
}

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
    public int Broadcast(FeatureStreamMessage message) => BroadcastLocally(message);

    // The task's realtime relay follows the feature log once and broadcasts every change in
    // generation order, so a session has nothing to read from the store while it has been offered
    // everything the relay has broadcast. Its periodic store read then becomes a memory check
    // instead of one query per session per interval (specification section 12 item 9). Without an
    // attached, positioned relay, or once a session falls behind it, the session reads the store.
    // SSE sessions use this; WebSocket control subscriptions advance their own poll cursors and
    // still read the store on every interval.
    private RelayAttachment? _relayAttachment;
    private long _relayedThrough;
    private long _broadcastStartedThrough;

    private sealed class RelayAttachment(Func<long> position)
    {
        public Func<long> Position { get; } = position;
    }

    internal void AttachRelay(Func<long> position)
        => Volatile.Write(ref _relayAttachment, new RelayAttachment(position));

    internal void DetachRelay() => Volatile.Write(ref _relayAttachment, null);

    // Called after a change has been offered to every local session.
    internal void MarkRelayed(long generation) => InterlockedMax(ref _relayedThrough, generation);

    // Called when the relay could not offer a change to local sessions. Every session must then
    // read the store through it, even after later changes are offered live.
    internal void MarkUnrelayed(long generation) => InterlockedMax(ref _storeReadRequiredThrough, generation);

    // Called when a store read stopped at a change it could not decide on. Frames offered to the
    // session meanwhile may have been discarded, so the read covers them too.
    internal void RequireStoreRead(Guid sessionId, long cursor)
    {
        if (_sessions.TryGetValue(sessionId, out var entry))
        {
            entry.RequireStoreRead(Math.Max(cursor, Interlocked.Read(ref _broadcastStartedThrough)));
        }
    }

    private long _storeReadRequiredThrough;

    // Null when the session must read the store. Otherwise the cursor it may move to without one:
    // everything offered to it once its channel is empty (written or discarded by its writer), or
    // its current cursor while offered frames are still queued. Moving the cursor keeps the next
    // real store read, and the delivered-cursor floor, as current as a read would have.
    internal long? StorePollSkipCursor(Guid sessionId, long replayCursor)
    {
        var relay = Volatile.Read(ref _relayAttachment);
        if (relay is null || !_sessions.TryGetValue(sessionId, out var entry))
        {
            return null;
        }

        var position = relay.Position();
        if (position <= 0)
        {
            return null;
        }

        // Each session must durably cover its first positioned reading of this attachment.
        // A later offered change cannot prove coverage of an earlier startup or joining gap.
        // Relayed is read before considered: a change is considered before it is relayed.
        var relayed = Math.Max(Interlocked.Read(ref _relayedThrough), position);
        var attachmentFloor = Math.Max(relayed, Interlocked.Read(ref _broadcastStartedThrough));
        if (replayCursor < entry.GetRelayReadFloor(relay, attachmentFloor))
        {
            return null;
        }
        var considered = entry.ConsideredThrough;
        if (Math.Max(considered, replayCursor) < relayed)
        {
            return null;
        }

        var proposed = entry.Channel.Reader.TryPeek(out _) ? replayCursor : Math.Max(replayCursor, considered);
        // Capture advancement before checking the floors: a later considered generation must
        // never cover an earlier dropped change that this session has not read from the store.
        if (replayCursor < Interlocked.Read(ref _storeReadRequiredThrough) ||
            replayCursor < entry.StoreReadRequiredThrough ||
            !ReferenceEquals(relay, Volatile.Read(ref _relayAttachment)))
        {
            return null;
        }

        return proposed;
    }

    private static void InterlockedMax(ref long target, long value)
    {
        var seen = Interlocked.Read(ref target);
        while (value > seen)
        {
            var prior = Interlocked.CompareExchange(ref target, value, seen);
            if (prior == seen)
            {
                return;
            }
            seen = prior;
        }
    }

    private int BroadcastLocally(FeatureStreamMessage message)
    {
        if (!message.IsHeartbeat)
        {
            // A joining session can miss an enumeration before MarkRelayed completes.
            InterlockedMax(ref _broadcastStartedThrough, message.Envelope.Cursor);
        }

        var delivered = 0;
        var parse = new BroadcastParse();
        foreach (var (id, entry) in _sessions)
        {
            if (entry.Cts.IsCancellationRequested)
            {
                continue;
            }

            if (message.IsHeartbeat)
            {
                if (TryQueueMessage(id, entry, message))
                {
                    delivered++;
                }

                continue;
            }

            delivered += OfferChange(id, entry, message, parse);
        }

        return delivered;
    }

    private sealed class BroadcastParse
    {
        public IReadOnlyDictionary<string, JsonElement>? Properties;
        public bool Parsed;
    }

    private int OfferChange(Guid sessionId, SessionEntry entry, FeatureStreamMessage message, BroadcastParse parse)
    {
        var parsedProperties = parse.Properties;
        var propertiesParsed = parse.Parsed;
        var routes = _routabilityGuard?.ValidRoutes;
        var matches = entry.GetMatchingSubscriptions(
            message.Envelope,
            message.GeometryEnvelope,
            message.PropertiesJson,
            ref parsedProperties,
            ref propertiesParsed);
        parse.Properties = parsedProperties;
        parse.Parsed = propertiesParsed;
        if (matches.Length == 0)
        {
            if (entry.AnyRejectedByRoutability(message.Envelope)
                || !ReferenceEquals(routes, _routabilityGuard?.ValidRoutes))
            {
                entry.RequireStoreRead(message.Envelope.Cursor);
            }
            else
            {
                entry.MarkConsidered(message.Envelope.Cursor);
            }

            return 0;
        }

        // Queue speculatively. Send-time dedup decides who delivers; claiming the slot here
        // would hide events the bounded channel later drops.
        var delivered = 0;
        var allQueued = true;
        foreach (var match in matches)
        {
            var subscriptionMessage = message with
            {
                Envelope = (match.Envelope ?? message.Envelope) with { SubscriptionId = match.SubscriptionId },
                SubscriptionGeneration = match.Generation
            };
            var queued = TryQueueMessage(sessionId, entry, subscriptionMessage);
            delivered += queued ? 1 : 0;
            allQueued &= queued;
        }

        if (allQueued)
        {
            entry.MarkConsidered(message.Envelope.Cursor);
        }
        else
        {
            entry.RequireStoreRead(message.Envelope.Cursor);
        }

        return delivered;
    }

    private bool TryQueueMessage(Guid sessionId, SessionEntry entry, FeatureStreamMessage message)
    {
        if (!entry.Channel.Writer.TryWrite(message))
        {
            if (entry.DrainStarted)
            {
                if (entry.TryConsumeDrainGrace())
                {
                    // Still clearing inherited replay backlog — silently drop.
                    return false;
                }

                // Grace exhausted — genuine slow consumer.
                Interlocked.Increment(ref _slowConsumerDrops);
                FeatureStreamLog.SlowConsumerDropped(_logger, sessionId);
                RemoveSession(sessionId, FeatureStreamDisconnectReason.SlowConsumer);
            }

            // Pre-drain (replay window): silently drop to avoid disconnecting
            // a healthy reconnecting client. The drain dedup will handle overlap.
            return false;
        }

        if (!message.IsHeartbeat)
        {
            entry.UpdateLastQueuedCursor(message.Envelope.Cursor);
        }

        return true;
    }

    public void BroadcastHeartbeat()
    {
        var heartbeat = FeatureStreamMessage.Heartbeat();
        long sent = 0;
        foreach (var (id, entry) in _sessions)
        {
            if (entry.Cts.IsCancellationRequested)
            {
                continue;
            }

            if (!entry.Channel.Writer.TryWrite(heartbeat))
            {
                if (entry.DrainStarted)
                {
                    if (entry.TryConsumeDrainGrace())
                    {
                        continue;
                    }

                    Interlocked.Increment(ref _slowConsumerDrops);
                    FeatureStreamLog.SlowConsumerDropped(_logger, id);
                    RemoveSession(id, FeatureStreamDisconnectReason.SlowConsumer);
                }
            }
            else
            {
                Interlocked.Increment(ref _heartbeatsSent);
                sent++;
            }
        }

        _metrics.RecordHeartbeatsSent(sent);
    }

    public bool TryWriteToSession(Guid sessionId, FeatureStreamMessage message)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            return false;
        }

        if (!entry.Channel.Writer.TryWrite(message))
        {
            Interlocked.Increment(ref _slowConsumerDrops);
            FeatureStreamLog.SlowConsumerDropped(_logger, sessionId);
            RemoveSession(sessionId, FeatureStreamDisconnectReason.SlowConsumer);
            return false;
        }

        entry.UpdateLastQueuedCursor(message.Envelope.Cursor);
        return true;
    }
}

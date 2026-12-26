// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.WebSockets;
using System.Text.Json;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Events;

namespace Honua.Server.Features.Streaming;

internal static partial class FeatureStreamEndpoints
{
    private static async Task<long> ReplayToWebSocketAsync(
        WebSocket webSocket,
        SemaphoreSlim writeLock,
        IFeatureChangeEventStore eventStore,
        long fromCursor,
        int batchSize,
        ILogger logger,
        Guid sessionId,
        CancellationToken cancellationToken,
        StreamSubscriptionFilter? subscriptionFilter = null,
        string? subscriptionId = null,
        FeatureStreamSessionManager? sessionManager = null,
        long subscriptionGeneration = 0,
        FeatureStreamDeliveredCursorWindow? liveDelivered = null)
    {
        var cursor = fromCursor;
        var delivered = 0L;
        await EnsureWebSocketReplayableAfterAsync(new WebSocketReplayContext(
            new FeatureStreamReplayContext(eventStore, logger, sessionId, subscriptionId), webSocket, writeLock)
        { SessionManager = sessionManager }, fromCursor, cancellationToken)
            .ConfigureAwait(false);
        while (!cancellationToken.IsCancellationRequested)
        {
            var events = await eventStore.QueryAsync(new FeatureChangeEventQuery(cursor, null, null, batchSize), cancellationToken).ConfigureAwait(false);
            await EnsureWebSocketReplayableAfterAsync(new WebSocketReplayContext(
                new FeatureStreamReplayContext(eventStore, logger, sessionId, subscriptionId), webSocket, writeLock)
            { SessionManager = sessionManager }, cursor, cancellationToken)
                .ConfigureAwait(false);

            // Authorize the fetched batch after its read so later commits cannot enter under an older policy.
            await RefreshReplayPolicyAsync(sessionManager, subscriptionFilter, cancellationToken).ConfigureAwait(false);

            FeatureStreamLog.ReplayStarted(logger, events.Count, cursor, sessionId);

            foreach (var evt in events)
            {
                var envelope = FeatureStreamPublisher.ToEnvelope(evt) with { SubscriptionId = subscriptionId };
                var isWanted = subscriptionFilter is null
                    ? true
                    : subscriptionFilter.Decide(envelope, evt.GeometryEnvelope, evt.PropertiesJson);
                if (isWanted is null)
                {
                    // Stay before the change: the next read decides on it.
                    sessionManager?.RequireStoreRead(sessionId, evt.Cursor);
                    sessionManager?.RecordReplayEventsDelivered(WebSocketTransport, delivered);
                    return cursor;
                }

                cursor = evt.Cursor;

                // The live path already sent this cursor (it arrived ahead of the sweep, or
                // out of order below the live high-water mark): skip it so the sweep that
                // resumes from the swept floor does not re-send it.
                if (liveDelivered is not null && liveDelivered.WasDeliveredLive(evt.Cursor))
                {
                    continue;
                }

                // Apply subscription filter during replay — advance cursor past filtered events.
                if (isWanted is false)
                {
                    continue;
                }

                if (subscriptionFilter is StreamSubscriptionFilter securedFilter)
                {
                    envelope = securedFilter.Project(envelope);
                }

                // When a session manager and generation are supplied, claim the
                // (event, subscription) slot atomically. The claim also verifies
                // the subscription's generation, fencing stale replays after an
                // unsubscribe/replacement (although the per-connection control
                // loop is single-threaded, so this matches the writer-side
                // contract). Whichever send-time path wins the atomic test-and-
                // set sends the frame; the other observes the recorded key and
                // skips.
                if (sessionManager is not null && subscriptionId is not null && subscriptionGeneration > 0)
                {
                    if (sessionManager.TryClaimSubscriptionDelivery(sessionId, subscriptionId, subscriptionGeneration, evt.EventId)
                        != SubscriptionDeliveryClaim.Claimed)
                    {
                        continue;
                    }
                }
                else if (sessionManager is not null && subscriptionId is not null &&
                    // Generation-less call site (legacy/test); fall back to the dedup-only path.
                    !sessionManager.TryRememberSubscriptionDelivery(sessionId, subscriptionId, evt.EventId))
                {
                    continue;
                }

                // Sequence is allocated only for frames that survive filtering and dedup, and
                // INSIDE the write lock, so allocation order is wire order even when the writer
                // task is draining the same subscription concurrently.
                if (!await SendStampedWebSocketJsonAsync(
                        webSocket,
                        writeLock,
                        envelope,
                        sessionManager,
                        sessionId,
                        subscriptionId,
                        subscriptionGeneration,
                        cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                liveDelivered?.MarkDelivered(evt.Cursor);
                delivered++;
            }

            if (events.Count < batchSize)
            {
                await EnsureWebSocketReplayableAfterAsync(new WebSocketReplayContext(
                    new FeatureStreamReplayContext(eventStore, logger, sessionId, subscriptionId), webSocket, writeLock)
                { SessionManager = sessionManager }, cursor, cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
        }

        sessionManager?.RecordReplayEventsDelivered(WebSocketTransport, delivered);
        return cursor;
    }

    // A failed route refresh leaves the routes missing, and the filter then decides nothing.
    private static async Task RefreshReplayPolicyAsync(
        FeatureStreamSessionManager? sessionManager,
        StreamSubscriptionFilter? filter,
        CancellationToken cancellationToken)
    {
        if (filter is not null && sessionManager is not null)
        {
            await sessionManager.RefreshRoutabilityAsync(cancellationToken).ConfigureAwait(false);
        }

        if (filter?.SubscriberSecurity is { } security)
        {
            await security.RefreshForReplayAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record WebSocketReplayContext(
        FeatureStreamReplayContext Replay,
        WebSocket Socket,
        SemaphoreSlim WriteLock)
    {
        public FeatureStreamSessionManager? SessionManager { get; init; }
    }

    private static async Task EnsureWebSocketReplayableAfterAsync(
        WebSocketReplayContext context,
        long cursor,
        CancellationToken cancellationToken)
    {
        try
        {
            await EnsureReplayableAfterAsync(context.Replay, cursor, cancellationToken).ConfigureAwait(false);
        }
        catch (FeatureStreamReplayWindowGapException)
        {
            // Send before the caller disconnects the session and cancels its write token.
            var head = await context.Replay.EventStore.GetCurrentCursorAsync(cancellationToken).ConfigureAwait(false);
            await SendWebSocketJsonAsync(context.Socket, context.WriteLock,
                JsonSerializer.SerializeToUtf8Bytes(new FeatureStreamResetFrame
                {
                    Reason = RealtimeResetReasons.Retention,
                    Head = FeatureStreamCursor.Format(head)
                }, FeatureStreamJsonContext.Default.FeatureStreamResetFrame), cancellationToken).ConfigureAwait(false);
            context.SessionManager?.RecordReset(context.Replay.SessionId, RealtimeResetReasons.Retention);
            throw;
        }
    }

    private static async Task<long> ReplayToSseAsync(
        HttpResponse response,
        IFeatureChangeEventStore eventStore,
        long fromCursor,
        int batchSize,
        ILogger logger,
        Guid sessionId,
        FeatureStreamSessionManager sessionManager,
        CancellationToken cancellationToken,
        StreamSubscriptionFilter? subscriptionFilter = null,
        string? subscriptionId = null,
        long subscriptionGeneration = 0,
        FeatureStreamDeliveredCursorWindow? liveDelivered = null)
    {
        var cursor = fromCursor;
        var delivered = 0L;
        await EnsureReplayableAfterAsync(new FeatureStreamReplayContext(eventStore, logger, sessionId, subscriptionId), fromCursor, cancellationToken)
            .ConfigureAwait(false);
        while (!cancellationToken.IsCancellationRequested)
        {
            var events = await eventStore.QueryAsync(new FeatureChangeEventQuery(cursor, null, null, batchSize), cancellationToken).ConfigureAwait(false);
            await EnsureReplayableAfterAsync(new FeatureStreamReplayContext(eventStore, logger, sessionId, subscriptionId), cursor, cancellationToken)
                .ConfigureAwait(false);

            // Authorize the fetched batch after its read so later commits cannot enter under an older policy.
            await RefreshReplayPolicyAsync(sessionManager, subscriptionFilter, cancellationToken).ConfigureAwait(false);

            FeatureStreamLog.ReplayStarted(logger, events.Count, cursor, sessionId);

            foreach (var evt in events)
            {
                var envelope = FeatureStreamPublisher.ToEnvelope(evt) with { SubscriptionId = subscriptionId };
                var isWanted = subscriptionFilter is null
                    ? true
                    : subscriptionFilter.Decide(envelope, evt.GeometryEnvelope, evt.PropertiesJson);
                if (isWanted is null)
                {
                    // Stay before the change: the next read decides on it.
                    sessionManager.RequireStoreRead(sessionId, evt.Cursor);
                    sessionManager.RecordReplayEventsDelivered(SseTransport, delivered);
                    return cursor;
                }

                cursor = evt.Cursor;

                // The live path already sent this cursor (it arrived ahead of the sweep, or
                // out of order below the live high-water mark): skip it so the sweep that
                // resumes from the swept floor does not re-send it.
                if (liveDelivered is not null && liveDelivered.WasDeliveredLive(evt.Cursor))
                {
                    continue;
                }

                // Apply subscription filter during replay — advance cursor past filtered events.
                if (isWanted is false)
                {
                    continue;
                }

                if (subscriptionFilter is StreamSubscriptionFilter securedFilter)
                {
                    envelope = securedFilter.Project(envelope);
                }

                var stampedEnvelope = StampSequence(
                    envelope,
                    sessionManager,
                    sessionId,
                    subscriptionId,
                    subscriptionGeneration);
                if (stampedEnvelope is null)
                {
                    continue;
                }

                envelope = stampedEnvelope;

                await WriteSseEventAsync(
                    response,
                    "feature-change",
                    envelope,
                    FeatureStreamJsonContext.Default.FeatureStreamEnvelope,
                    envelope.Cursor,
                    cancellationToken).ConfigureAwait(false);
                await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                sessionManager.RecordDelivery(sessionId, envelope.Timestamp);
                delivered++;
            }

            if (events.Count < batchSize)
            {
                await EnsureReplayableAfterAsync(new FeatureStreamReplayContext(eventStore, logger, sessionId, subscriptionId), cursor, cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
        }

        sessionManager.RecordReplayEventsDelivered(SseTransport, delivered);
        return cursor;
    }

    // Validate retention against the incoming cursor before delivering each page: advancing the
    // cursor first can hide a gap introduced while the query was running. A short read proves
    // exhaustion because generations are allocated under a lock held to commit.
    internal sealed record FeatureStreamReplayContext(
        IFeatureChangeEventStore EventStore,
        ILogger Logger,
        Guid SessionId,
        string? SubscriptionId);

    internal static async Task EnsureReplayableAfterAsync(
        FeatureStreamReplayContext context,
        long replayCursor,
        CancellationToken cancellationToken)
    {
        var window = await context.EventStore.GetRetentionWindowAsync(cancellationToken).ConfigureAwait(false);
        if (!window.HasGapAfter(replayCursor))
        {
            return;
        }

        var firstAvailableCursor = window.IsEmpty ? window.CurrentCursor : window.OldestRetainedCursor;
        FeatureStreamLog.ReplayWindowGapDetected(
            context.Logger,
            context.SessionId,
            context.SubscriptionId ?? FeatureStreamSessionManager.DefaultSubscriptionId,
            replayCursor,
            firstAvailableCursor);
        throw new FeatureStreamReplayWindowGapException(replayCursor, firstAvailableCursor);
    }

    // The sequence stays absent when no session can honor it, and a generation that is not current is not stamped.
    private static FeatureStreamEnvelope? StampSequence(
        FeatureStreamEnvelope envelope,
        FeatureStreamSessionManager? sessionManager,
        Guid sessionId,
        string? subscriptionId,
        long subscriptionGeneration)
    {
        if (sessionManager is null || subscriptionId is null)
        {
            return envelope;
        }

        return sessionManager.PrepareSubscriptionDelivery(sessionId, subscriptionId, subscriptionGeneration, envelope);
    }

    internal sealed class FeatureStreamReplayWindowGapException(
        long requestedCursor,
        long firstAvailableCursor)
        : Exception(
            $"Feature stream replay expected cursor {requestedCursor + 1}, "
            + $"but the first retained cursor is {firstAvailableCursor}.")
    {
    }
}

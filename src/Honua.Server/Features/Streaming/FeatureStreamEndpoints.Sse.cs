// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Events;

namespace Honua.Server.Features.Streaming;

internal static partial class FeatureStreamEndpoints
{
    private static async Task WriteSseEventAsync<T>(
        HttpResponse response,
        string eventName,
        T payload,
        JsonTypeInfo<T> jsonTypeInfo,
        long? id,
        CancellationToken cancellationToken)
    {
        if (id.HasValue)
        {
            await response.WriteAsync(
                string.Concat("id: ", FeatureStreamCursor.Format(id.Value), "\n"),
                cancellationToken).ConfigureAwait(false);
        }

        var json = JsonSerializer.Serialize(payload, jsonTypeInfo);
        await response.WriteAsync(
            string.Concat(
                "event: ", eventName, "\n",
                "data: ", json, "\n\n"),
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct SseHandshake(
        HttpContext Context,
        FeatureStreamSession Session,
        StreamSubscriptionFilter? Filter,
        FeatureStreamCursor Requested,
        long InitialLiveCursor)
    {
        public long? LiveStart { get; init; }
    }

    // False when the client left while the opening frames were being written.
    private static async Task<bool> WriteSseHandshakeAsync(SseHandshake handshake, CancellationToken cancellationToken)
    {
        try
        {
            await WriteSseEventAsync(
                handshake.Context.Response,
                "status",
                new FeatureStreamStatusFrame
                {
                    Status = "connected",
                    Message = "Feature stream connected.",
                    SessionId = handshake.Session.SessionId
                },
                FeatureStreamJsonContext.Default.FeatureStreamStatusFrame,
                null,
                cancellationToken).ConfigureAwait(false);

            if (handshake.Requested.Kind == FeatureStreamCursorKind.Epoch)
            {
                await WriteSseResetAsync(
                    handshake.Context.Response,
                    new FeatureStreamResetFrame
                    {
                        Reason = RealtimeResetReasons.CursorEpoch,
                        Head = FeatureStreamCursor.Format(handshake.InitialLiveCursor)
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            await AnnounceSseSubscriptionAsync(handshake).ConfigureAwait(false);
            await handshake.Context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private static Task WriteSseResetAsync(HttpResponse response, FeatureStreamResetFrame reset, CancellationToken cancellationToken)
        => WriteSseEventAsync(
            response,
            "reset",
            reset,
            FeatureStreamJsonContext.Default.FeatureStreamResetFrame,
            null,
            cancellationToken);

    private static async Task WriteSseTerminalErrorAsync(
        HttpResponse response,
        Guid sessionId,
        string subscriptionId,
        string message,
        CancellationToken cancellationToken)
    {
        try
        {
            await WriteSseEventAsync(
                response,
                "status",
                new FeatureStreamStatusFrame
                {
                    Status = "error",
                    Message = message,
                    SessionId = sessionId,
                    SubscriptionId = subscriptionId
                },
                FeatureStreamJsonContext.Default.FeatureStreamStatusFrame,
                null,
                cancellationToken).ConfigureAwait(false);
            await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The client is already gone; the stream is ending regardless.
        }
    }

    private static async Task HandleSseStream(
        FeatureStreamDependencies deps,
        ILogger logger,
        HttpContext context,
        FeatureStreamSession session,
        StreamSubscriptionFilter? subscriptionFilter,
        FeatureStreamSubscriptionMode mode)
    {
        var sessionManager = deps.SessionManager;
        var eventStore = deps.EventStore;
        var options = deps.Options.Value;
        var requested = FeatureStreamCursor.Parse(
            context.Request.Query["cursor"].ToString(),
            context.Request.Headers["Last-Event-ID"].ToString());
        if (requested.Kind == FeatureStreamCursorKind.Invalid)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var cursor = requested.Position;

        // Seal the live boundary before announcing admission. A client may commit
        // immediately after receiving headers; taking this cursor afterwards can
        // discard that first queued event as an already-delivered duplicate.
        var initialLiveCursor = cursor.HasValue ? 0
            : await eventStore.GetCurrentCursorAsync(context.RequestAborted).ConfigureAwait(false);

        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-store, no-transform";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        if (!await WriteSseHandshakeAsync(
            new SseHandshake(context, session, subscriptionFilter, requested, initialLiveCursor)
            {
                LiveStart = LiveStartCursor(requested, mode, initialLiveCursor)
            },
            context.RequestAborted).ConfigureAwait(false))
        {
            return;
        }

        if (subscriptionFilter is not null)
        {
            FeatureStreamLog.SessionCreatedWithFilter(logger, session.SessionId, subscriptionFilter.Summary);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, session.DisconnectToken);

        // Replay missed events directly to the SSE response, bypassing the bounded channel
        // so that large replay backlogs are not truncated by the buffer limit.
        // Live broadcasts flow into the channel concurrently; the drain deduplicates
        // using the replay cursor so events are delivered exactly once.
        var defaultGeneration = sessionManager.GetDefaultSubscriptionGeneration(session.SessionId);

        // Snapshot-then-delta: a baseline replaces the delta stream when the subscription is
        // fresh, or when the supplied resume cursor has fallen outside the retained window.
        string? snapshotReason = null;
        if (cursor.HasValue || (IsSnapshotMode(mode) && subscriptionFilter is StreamSubscriptionFilter))
        {
            try
            {
                snapshotReason = cursor.HasValue
                    ? await ResolveResnapshotReasonAsync(eventStore, cursor.Value, linkedCts.Token).ConfigureAwait(false)
                    : FeatureStreamSnapshotReasons.Initial;
            }
            catch (OperationCanceledException) when (linkedCts.Token.IsCancellationRequested)
            {
                return;
            }
        }

        bool hasReplay = cursor.HasValue || snapshotReason is not null;
        long replayCursor = 0;
        if (snapshotReason is not null)
        {
            try
            {
                if (cursor.HasValue)
                {
                    var head = await eventStore.GetCurrentCursorAsync(linkedCts.Token).ConfigureAwait(false);
                    var resetReason = ResetReasonFor(snapshotReason);
                    await WriteSseResetAsync(context.Response, new FeatureStreamResetFrame { Reason = resetReason, Head = FeatureStreamCursor.Format(head) }, linkedCts.Token)
                        .ConfigureAwait(false);
                    session.Lifecycle?.RecordReset(resetReason);
                    var snapshotScopeError = ValidateSnapshotScope(FeatureStreamSubscriptionMode.Snapshot, subscriptionFilter);
                    if (snapshotScopeError is not null)
                    {
                        await WriteSseTerminalErrorAsync(context.Response, session.SessionId,
                            FeatureStreamSessionManager.DefaultSubscriptionId,
                            snapshotScopeError, linkedCts.Token).ConfigureAwait(false);
                        await context.Response.Body.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                        return;
                    }
                }

                if (subscriptionFilter is not StreamSubscriptionFilter snapshotFilter)
                {
                    return;
                }

                var snapshotResult = await EmitSnapshotAsync(
                    deps,
                    logger,
                    CreateSseSnapshotSink(mode, context.Response),
                    session.SessionId,
                    FeatureStreamSessionManager.DefaultSubscriptionId,
                    defaultGeneration,
                    snapshotFilter,
                    snapshotReason,
                    linkedCts.Token).ConfigureAwait(false);

                // A truncated baseline must not become a resumable checkpoint, and withholding
                // the snapshot-end id is not sufficient on its own: continuing into delta
                // delivery lets the FIRST subsequent feature-change publish an id, which
                // advances Last-Event-ID past the incomplete baseline and makes the reconnect
                // look replayable. The features the cap dropped did not change, so no delta
                // will ever carry them. End the stream instead — the client reconnects with no
                // Last-Event-ID and takes a fresh snapshot.
                if (!snapshotResult.Complete)
                {
                    // Name the bound that truncated the baseline before closing. A silent close
                    // is indistinguishable from a dropped connection, which is precisely the
                    // ambiguity that made an unservable snapshot look like an untyped failure.
                    await WriteSseTerminalErrorAsync(
                        context.Response,
                        session.SessionId,
                        FeatureStreamSessionManager.DefaultSubscriptionId,
                        snapshotResult.IncompleteReason is { } incompleteReason
                            ? $"The baseline snapshot was incomplete: {incompleteReason}. Reconnect without a cursor to take a fresh snapshot."
                            : "The baseline snapshot was incomplete; reconnect without a cursor to take a fresh snapshot.",
                        linkedCts.Token).ConfigureAwait(false);
                    return;
                }

                replayCursor = snapshotResult.BaselineCursor;
            }
            catch (OperationCanceledException) when (linkedCts.Token.IsCancellationRequested)
            {
                return; // Client disconnected during snapshot.
            }
            catch (IOException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The response is already committed, so no problem document can be produced here.
                // End with a terminal error frame instead of letting the exception unwind into an
                // aborted connection that the caller (or an intermediary) reports as an untyped
                // 500.
                FeatureStreamLog.SnapshotEmitFailed(
                    logger,
                    session.SessionId,
                    FeatureStreamSessionManager.DefaultSubscriptionId,
                    exception);
                await WriteSseTerminalErrorAsync(
                    context.Response,
                    session.SessionId,
                    FeatureStreamSessionManager.DefaultSubscriptionId,
                    "The baseline snapshot could not be completed. Reconnect to take a fresh snapshot.",
                    linkedCts.Token).ConfigureAwait(false);
                return;
            }
        }
        else if (hasReplay)
        {
            try
            {
                replayCursor = await ReplayToSseAsync(
                    context.Response,
                    eventStore,
                    cursor!.Value,
                    options.ReplayBatchSize,
                    logger,
                    session.SessionId,
                    sessionManager,
                    linkedCts.Token,
                    subscriptionFilter,
                    FeatureStreamSessionManager.DefaultSubscriptionId,
                    defaultGeneration).ConfigureAwait(false);

                // Catch-up: replay events published during the main replay window that
                // were silently dropped from the bounded channel pre-drain.
                replayCursor = await ReplayToSseAsync(
                    context.Response,
                    eventStore,
                    replayCursor,
                    options.ReplayBatchSize,
                    logger,
                    session.SessionId,
                    sessionManager,
                    linkedCts.Token,
                    subscriptionFilter,
                    FeatureStreamSessionManager.DefaultSubscriptionId,
                    defaultGeneration).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linkedCts.Token.IsCancellationRequested)
            {
                return; // Admin disconnect, slow-consumer removal, or request aborted during replay.
            }
            catch (FeatureStreamReplayWindowGapException)
            {
                await RecoverSseReplayGapAsync(
                    new SseReplayRecovery(deps, logger, context) { Session = session, Filter = subscriptionFilter, Mode = mode },
                    linkedCts.Token).ConfigureAwait(false);
                return;
            }
            catch (UnauthorizedAccessException)
            {
                sessionManager.RemoveSession(session.SessionId, FeatureStreamDisconnectReason.PolicyRevoked);
                return;
            }
            catch (IOException)
            {
                return; // Client disconnected during replay.
            }
            catch (ObjectDisposedException)
            {
                return; // Response stream disposed during replay.
            }
        }
        else
        {
            replayCursor = initialLiveCursor;
        }

        // Activate drain with buffer-sized grace for replay sessions so concurrent
        // overflows during the handoff are absorbed instead of disconnecting.
        sessionManager.MarkDrainStarted(session.SessionId,
            hasReplay ? options.MaxBufferPerConnection : 0);

        if (!hasReplay)
        {
            // Fresh live stream — no replay path, nothing to recover.
            sessionManager.ClearDrainGrace(session.SessionId);
        }

        // Convergent handoff: alternately drain the channel and sweep the store
        // until both are simultaneously empty.  Exits only when the channel is
        // empty AND the store has no new events, so ClearDrainGrace runs with
        // an empty channel and no unrecoverable grace-drops.
        try
        {
            if (hasReplay)
            {
                long previousCursor;
                do
                {
                    // Drain channel for headroom only — the store sweep below
                    // delivers everything in cursor order including grace-drops.
                    while (session.Reader.TryRead(out _))
                    {
                        // Discard: the store sweep delivers these in cursor order.
                    }

                    previousCursor = replayCursor;
                    replayCursor = await ReplayToSseAsync(
                        context.Response,
                        eventStore,
                        replayCursor,
                        options.ReplayBatchSize,
                        logger,
                        session.SessionId,
                        sessionManager,
                        linkedCts.Token,
                        subscriptionFilter,
                        FeatureStreamSessionManager.DefaultSubscriptionId).ConfigureAwait(false);
                } while (replayCursor > previousCursor || session.Reader.TryPeek(out _));
            }

            // For replay sessions, grace clear is deferred to the first drain
            // iteration (below) so the reader creates headroom for the final sweep.
            // For fresh sessions, grace was already cleared above.
            bool handoffDone = !hasReplay;

            // Default-subscription delivery fence. replayCursor is the
            // durable-store sweep floor and only advances through store sweeps; live sends
            // are remembered per cursor instead of raising a high-water mark, so a frame
            // that arrives after a higher cursor is still delivered once.
            var liveDelivered = new FeatureStreamDeliveredCursorWindow(replayCursor);

            // Deadline-based poll scheduling: nextPollAt advances by exactly one
            // interval per fire, regardless of how many channel-traffic loop
            // iterations elapsed in between. Without an absolute deadline,
            // continuous local broadcasts win the WhenAny race every iteration
            // and each round resets the poll delay to a fresh full interval,
            // starving the durable-store recovery path indefinitely.
            var nextPollAt = DateTimeOffset.UtcNow + options.CrossNodeSyncInterval;

            while (!linkedCts.Token.IsCancellationRequested)
            {
#pragma warning disable CA2000 // The using declaration disposes it on every path; replay revalidation confuses the interprocedural analysis.
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token, session.ServiceRestartToken);
#pragma warning restore CA2000
                var waitToReadTask = session.Reader.WaitToReadAsync(waitCts.Token).AsTask();
                var diff = nextPollAt - DateTimeOffset.UtcNow;
                var remainingDelay = diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
                var waitForPollTask = Task.Delay(remainingDelay, waitCts.Token);
                var completed = await Task.WhenAny(waitToReadTask, waitForPollTask).ConfigureAwait(false);
                if (session.ServiceRestart)
                {
                    break; // Between frames: the endpoint writes the retry frame.
                }

                if (completed == waitForPollTask)
                {
                    waitCts.Cancel();
                    try
                    {
                        await waitToReadTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (waitCts.Token.IsCancellationRequested)
                    {
                        // Ignore expected cancellation for the alternate waiter.
                    }

                    if (sessionManager.StorePollSkipCursor(session.SessionId, replayCursor) is { } covered)
                    {
                        replayCursor = covered;
                        liveDelivered.AdvanceFloor(replayCursor);
                        nextPollAt = DateTimeOffset.UtcNow + options.CrossNodeSyncInterval;
                        continue;
                    }

                    replayCursor = await ReplayToSseAsync(
                        context.Response,
                        eventStore,
                        replayCursor,
                        options.ReplayBatchSize,
                        logger,
                        session.SessionId,
                        sessionManager,
                        linkedCts.Token,
                        subscriptionFilter,
                        FeatureStreamSessionManager.DefaultSubscriptionId,
                        liveDelivered: liveDelivered).ConfigureAwait(false);
                    liveDelivered.AdvanceFloor(replayCursor);
                    nextPollAt = DateTimeOffset.UtcNow + options.CrossNodeSyncInterval;
                    continue;
                }

                waitCts.Cancel();
                if (!await waitToReadTask.ConfigureAwait(false))
                {
                    break;
                }

                try
                {
                    await waitForPollTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (waitCts.Token.IsCancellationRequested)
                {
                    // Ignore expected cancellation for the alternate waiter.
                }

                while (session.Reader.TryRead(out var message))
                {
                    if (!handoffDone)
                    {
                        bool progress;
                        do
                        {
                            progress = false;
                            while (session.Reader.TryRead(out _))
                            {
                                // Discard: the store sweep delivers these in cursor order.
                            }

                            long prev = replayCursor;
                            replayCursor = await ReplayToSseAsync(
                                context.Response,
                                eventStore,
                                replayCursor,
                                options.ReplayBatchSize,
                                logger,
                                session.SessionId,
                                sessionManager,
                                linkedCts.Token,
                                subscriptionFilter,
                                FeatureStreamSessionManager.DefaultSubscriptionId,
                                defaultGeneration,
                                liveDelivered).ConfigureAwait(false);
                            liveDelivered.AdvanceFloor(replayCursor);
                            if (replayCursor > prev)
                            {
                                progress = true;
                            }
                        } while (progress || session.Reader.TryPeek(out _));

                        sessionManager.ClearDrainGrace(session.SessionId);
                        handoffDone = true;
                        continue;
                    }

                    // Drop only frames already handled: at or below the swept floor, or
                    // already delivered live. A lower cursor that was never delivered is
                    // still sent.
                    if (!message.IsHeartbeat && liveDelivered.IsHandled(message.Envelope.Cursor))
                    {
                        continue;
                    }

                    if (message.IsHeartbeat)
                    {
                        await WriteSseEventAsync(
                            context.Response,
                            "heartbeat",
                            new FeatureStreamHeartbeat(),
                            FeatureStreamJsonContext.Default.FeatureStreamHeartbeat,
                            null,
                            linkedCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        var liveEnvelope = StampSequence(
                            message.Envelope,
                            sessionManager,
                            session.SessionId,
                            FeatureStreamSessionManager.DefaultSubscriptionId,
                            defaultGeneration);
                        if (liveEnvelope is null)
                        {
                            continue;
                        }

                        await WriteSseEventAsync(
                            context.Response,
                            "feature-change",
                            liveEnvelope,
                            FeatureStreamJsonContext.Default.FeatureStreamEnvelope,
                            liveEnvelope.Cursor,
                            linkedCts.Token).ConfigureAwait(false);

                        liveDelivered.MarkDelivered(liveEnvelope.Cursor);
                        session.Lifecycle?.RecordDelivery(liveEnvelope.Timestamp);
                    }

                    await context.Response.Body.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                }

                // Drained the burst. If the poll deadline elapsed during the
                // drain, run the poll inline now — otherwise continuous broadcast
                // traffic could keep us pinned in the read branch and the
                // durable-store sweep would never fire.
                if (DateTimeOffset.UtcNow >= nextPollAt &&
                    sessionManager.StorePollSkipCursor(session.SessionId, replayCursor) is { } drainedThrough)
                {
                    replayCursor = drainedThrough;
                    liveDelivered.AdvanceFloor(replayCursor);
                    nextPollAt = DateTimeOffset.UtcNow + options.CrossNodeSyncInterval;
                }
                else if (DateTimeOffset.UtcNow >= nextPollAt)
                {
                    replayCursor = await ReplayToSseAsync(
                        context.Response,
                        eventStore,
                        replayCursor,
                        options.ReplayBatchSize,
                        logger,
                        session.SessionId,
                        sessionManager,
                        linkedCts.Token,
                        subscriptionFilter,
                        FeatureStreamSessionManager.DefaultSubscriptionId,
                        liveDelivered: liveDelivered).ConfigureAwait(false);
                    liveDelivered.AdvanceFloor(replayCursor);
                    nextPollAt = DateTimeOffset.UtcNow + options.CrossNodeSyncInterval;
                }
            }
        }
        catch (OperationCanceledException) when (linkedCts.Token.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (FeatureStreamReplayWindowGapException)
        {
            await RecoverSseReplayGapAsync(
                new SseReplayRecovery(deps, logger, context) { Session = session, Filter = subscriptionFilter, Mode = mode },
                linkedCts.Token).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            sessionManager.RemoveSession(session.SessionId, FeatureStreamDisconnectReason.PolicyRevoked);
        }
        catch (IOException)
        {
            // Client disconnected.
        }
        catch (ObjectDisposedException)
        {
            // Response stream already disposed.
        }
    }

    private static async Task AnnounceSseSubscriptionAsync(SseHandshake handshake)
    {
        if (handshake.Filter is not null)
        {
            await WriteSseEventAsync(
                handshake.Context.Response,
                "status",
                new FeatureStreamStatusFrame
                {
                    Status = "subscribed",
                    Message = "Initial subscription accepted.",
                    SessionId = handshake.Session.SessionId,
                    SubscriptionId = FeatureStreamSessionManager.DefaultSubscriptionId,
                    Cursor = handshake.LiveStart
                },
                FeatureStreamJsonContext.Default.FeatureStreamStatusFrame,
                null,
                handshake.Context.RequestAborted).ConfigureAwait(false);
        }
    }

    private sealed record SseReplayRecovery(
        FeatureStreamDependencies Dependencies,
        ILogger Logger,
        HttpContext Context)
    {
        public required FeatureStreamSession Session { get; init; }
        public StreamSubscriptionFilter? Filter { get; init; }
        public FeatureStreamSubscriptionMode Mode { get; init; }
    }

    private static async Task RecoverSseReplayGapAsync(
        SseReplayRecovery recovery,
        CancellationToken cancellationToken)
    {
        var deps = recovery.Dependencies;
        var response = recovery.Context.Response;
        try
        {
            var head = await deps.EventStore.GetCurrentCursorAsync(cancellationToken).ConfigureAwait(false);
            await WriteSseResetAsync(response, new FeatureStreamResetFrame { Reason = RealtimeResetReasons.Retention, Head = FeatureStreamCursor.Format(head) }, cancellationToken).ConfigureAwait(false);
            recovery.Session.Lifecycle?.RecordReset(RealtimeResetReasons.Retention);
            var snapshotScopeError = ValidateSnapshotScope(FeatureStreamSubscriptionMode.Snapshot, recovery.Filter);
            if (snapshotScopeError is not null)
            {
                await WriteSseTerminalErrorAsync(response, recovery.Session.SessionId,
                    FeatureStreamSessionManager.DefaultSubscriptionId, snapshotScopeError, cancellationToken).ConfigureAwait(false);
                await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            await EmitSseRecoverySnapshotAsync(recovery, cancellationToken).ConfigureAwait(false);

            await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The response is ending; the last complete snapshot remains the checkpoint.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FeatureStreamLog.SnapshotEmitFailed(
                recovery.Logger,
                recovery.Session.SessionId,
                FeatureStreamSessionManager.DefaultSubscriptionId,
                exception);
            await WriteSseTerminalErrorAsync(
                response,
                recovery.Session.SessionId,
                FeatureStreamSessionManager.DefaultSubscriptionId,
                "The baseline snapshot could not be completed. Reconnect to take a fresh snapshot.",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EmitSseRecoverySnapshotAsync(SseReplayRecovery recovery, CancellationToken cancellationToken)
    {
        var deps = recovery.Dependencies;
        var response = recovery.Context.Response;
        if (recovery.Filter is StreamSubscriptionFilter { LayerIds: not null } filter)
        {
            var snapshotResult = await EmitSnapshotAsync(
                deps,
                recovery.Logger,
                CreateSseSnapshotSink(recovery.Mode, response),
                recovery.Session.SessionId,
                FeatureStreamSessionManager.DefaultSubscriptionId,
                deps.SessionManager.GetDefaultSubscriptionGeneration(recovery.Session.SessionId),
                filter,
                FeatureStreamSnapshotReasons.CursorExpired,
                cancellationToken).ConfigureAwait(false);
            if (!snapshotResult.Complete)
            {
                await WriteSseTerminalErrorAsync(
                    response,
                    recovery.Session.SessionId,
                    FeatureStreamSessionManager.DefaultSubscriptionId,
                    "The baseline snapshot was incomplete; reconnect without a cursor to take a fresh snapshot.",
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

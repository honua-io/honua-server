// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.Realtime;

namespace Honua.Server.Features.Admin;

internal sealed class AdminLiveStream(IServiceProvider services, IHostEnvironment environment,
    MigrationState migrationState)
{
    private const int SubscriberCapacity = 256;

    // A client that stops reading can fill the socket while the request stays open. Bound each
    // write so that client cannot pin the request.
    private static readonly TimeSpan ResponseWriteDeadline = TimeSpan.FromSeconds(10);

    public async Task HandleAsync(HttpContext context)
    {
        using var session = RealtimeStreamAdmission.TryOpen(context, RealtimeFamily.Admin, RealtimeStreamAdmission.SseTransport);
        if (session is null)
        {
            RealtimeStreamAdmission.WriteDraining(context.Response);
            return;
        }

        using var admission = RealtimeNotificationSessionLimiter.TryOpen(context);
        if (admission is null)
        {
            return;
        }

        await HandleSessionAsync(new AdminLiveConnection(context, session)).ConfigureAwait(false);
    }

    private async Task HandleSessionAsync(AdminLiveConnection live)
    {
        var context = live.Context;
        var topics = ParseTopics(context.Request.Query["topics"].ToString());
        var cursor = context.Request.Headers["Last-Event-ID"].ToString();
        var (validCursor, after) = ParseCursor(cursor);
        if (topics is null || !validCursor)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var provider = services.GetRequiredService<IRealtimeFanoutProvider>();
        // Seal the live boundary before returning status so the first client-triggered edit is replayable.
        after ??= (await provider.GetWindowAsync(RealtimeFamily.Admin, context.RequestAborted).ConfigureAwait(false)).Head;
        var channel = Channel.CreateBounded<RealtimeDelivery>(new BoundedChannelOptions(SubscriberCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        await using var subscription = provider.Subscribe(new RealtimeSubscriptionRequest(
            RealtimeFamily.Admin, topics, after, channel.Writer));
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-transform";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        try
        {
            await WriteAsync(context, "id: admin:" + after.Value.ToString(CultureInfo.InvariantCulture) + "\nevent: status\ndata: " +
                JsonSerializer.Serialize(CreateStatus(topics), AdminRealtimeJsonContext.Default.AdminRealtimeStatus) + "\n\n").ConfigureAwait(false);
            await StreamWithResetAsync(live, channel.Reader, subscription).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ChannelClosedException)
        {
            // The stream ends when the client disconnects or its bounded subscription closes.
        }
    }

    private static async Task StreamWithResetAsync(AdminLiveConnection live, ChannelReader<RealtimeDelivery> reader,
        IRealtimeSubscription subscription)
    {
        try
        {
            await StreamAsync(live, reader).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is
            RealtimeSubscriptionClosedException { Reason: RealtimeResetReasons.SlowConsumer } or
            ChannelClosedException { InnerException: RealtimeSubscriptionClosedException { Reason: RealtimeResetReasons.SlowConsumer } })
        {
            live.Session.RecordReset(RealtimeResetReasons.SlowConsumer);
            await WriteAsync(live.Context, Format(new RealtimeDelivery.Reset(RealtimeResetReasons.SlowConsumer,
                subscription.Position))).ConfigureAwait(false);
        }
    }

    private AdminRealtimeStatus CreateStatus(string[] topics)
        => new(migrationState.IsFailed ? "degraded" : "online", Environment.MachineName,
            environment.EnvironmentName, migrationState.Status.ToString().ToLowerInvariant(),
            migrationState.IsReady, DateTimeOffset.UtcNow, topics);

    internal static string[]? ParseTopics(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return AdminRealtimeContract.Topics;
        }
        var topics = value.Split(',', StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
        return topics.All(topic => AdminRealtimeContract.Topics.Contains(topic, StringComparer.Ordinal)) ? topics : null;
    }

    internal static (bool Valid, long? After) ParseCursor(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return (true, null);
        }
        if (!value.StartsWith("admin:", StringComparison.Ordinal) ||
            !long.TryParse(value.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
        {
            return (false, null);
        }
        return (true, sequence);
    }

    private static async Task StreamAsync(AdminLiveConnection live, ChannelReader<RealtimeDelivery> reader)
    {
        var (context, session) = live;
        using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
        var tick = heartbeat.WaitForNextTickAsync(context.RequestAborted).AsTask();
        var available = reader.WaitToReadAsync(context.RequestAborted).AsTask();
        // Cancelled when the lifecycle closes this session; first, so WhenAny prefers it over ready frames.
        var draining = Task.Delay(Timeout.InfiniteTimeSpan, session.DrainingToken);
        while (!context.RequestAborted.IsCancellationRequested)
        {
            var completed = await Task.WhenAny(draining, tick, available).ConfigureAwait(false);
            if (completed == draining)
            {
                await RealtimeStreamAdmission.WriteSseRetryAsync(context.Response, session, context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }
            if (completed == tick)
            {
                if (!await tick.ConfigureAwait(false)) { return; }
                await WriteAsync(context, ": heartbeat\n\n").ConfigureAwait(false);
                tick = heartbeat.WaitForNextTickAsync(context.RequestAborted).AsTask();
                continue;
            }
            if (!await available.ConfigureAwait(false)) { return; }
            while (reader.TryRead(out var delivery))
            {
                await WriteAsync(context, Format(delivery)).ConfigureAwait(false);
                if (delivery is RealtimeDelivery.Event item)
                {
                    session.RecordDelivery(item.Value.CreatedAt);
                }
                else if (delivery is RealtimeDelivery.Reset reset)
                {
                    session.RecordReset(reset.Reason);
                }
            }
            available = reader.WaitToReadAsync(context.RequestAborted).AsTask();
        }
    }

    private static string Format(RealtimeDelivery delivery) => delivery switch
    {
        RealtimeDelivery.Event item => $"id: {item.Value.Position}\nevent: {item.Value.Kind}\ndata: {JsonSerializer.Serialize(item.Value.Payload, AdminRealtimeJsonContext.Default.JsonElement)}\n\n",
        RealtimeDelivery.Reset reset => "event: reset\ndata: " + JsonSerializer.Serialize(
            new AdminLiveReset(reset.Reason, reset.Head), AdminRealtimeJsonContext.Default.AdminLiveReset) + "\n\n",
        _ => ": heartbeat\n\n"
    };

    private readonly record struct AdminLiveConnection(HttpContext Context, IRealtimeStreamSession Session);

    private static async Task WriteAsync(HttpContext context, string frame)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(ResponseWriteDeadline);
        await context.Response.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(timeout.Token).ConfigureAwait(false);
    }
}

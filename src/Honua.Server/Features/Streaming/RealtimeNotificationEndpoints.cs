// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Honua.Core.Features.Realtime;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Capabilities;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Realtime;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Streaming;

internal static partial class RealtimeNotificationEndpoints
{
    private static readonly string[] JobStatusPayloadProperties = ["status", "updatedAt"];
    public static void MapRealtimeNotificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/streaming")
            .WithCapabilityGate("realtime.feature-streams")
            .WithApiVersionSet().HasApiVersion(1, 0).WithTags("Streaming");
        group.MapGet("/layers", HandleLayersAsync)
            .AddEndpointFilter<LiveStreamAuthorizationFilter>()
            .WithMetadata(LongLivedStreamEndpointMetadata.Instance)
            .WithDisplayName("Stream Layer Changes")
            .AllowAnonymous();
        group.MapGet("/jobs", HandleJobsAsync)
            .AddEndpointFilter<LiveStreamAuthorizationFilter>()
            .WithMetadata(LongLivedStreamEndpointMetadata.Instance)
            .WithDisplayName("Stream Job Status")
            .AllowAnonymous();
    }

    internal static async Task<IResult> HandleJobsAsync(HttpContext context,
        [FromServices] IRealtimeFanoutProvider provider,
        [FromServices] IGeoprocessingJobService jobs)
    {
        var jobIds = context.Request.Query["jobId"].ToArray();
        if (jobIds.Length is < 1 or > 50 || jobIds.Any(string.IsNullOrWhiteSpace) ||
            jobIds.Any(id => id!.Length > 256) ||
            !TryParseCursor(context, RealtimeFamily.Jobs, out var after))
        {
            return Results.BadRequest();
        }
        var scopes = jobIds.Select(id => id!).Distinct(StringComparer.Ordinal).ToArray();
        try
        {
            foreach (var jobId in scopes)
            {
                await jobs.GetJobAsync(jobId, context.User, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (GeoprocessingNotFoundException)
        {
            return Results.NotFound();
        }
        catch (GeoprocessingAuthorizationException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        await StreamAsync(context, provider, new StreamRequest(RealtimeFamily.Jobs, scopes, after, async (item, token) =>
        {
            if (item.Kind != "job.status" || !scopes.Contains(item.ScopeKey, StringComparer.Ordinal))
            {
                return true;
            }
            // Re-evaluate current ownership and authorization for replay and live delivery.
            await jobs.GetJobAsync(item.ScopeKey, context.User, token).ConfigureAwait(false);
            await WriteFrameAsync(context.Response, new StreamFrame(item.Position, "job.status", writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jobId", item.ScopeKey);
                foreach (var name in JobStatusPayloadProperties)
                {
                    if (item.Payload.TryGetProperty(name, out var value))
                    {
                        writer.WritePropertyName(name);
                        value.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }), token).ConfigureAwait(false);
            return true;
        })).ConfigureAwait(false);
        return Results.Empty;
    }

    internal static bool TryParseCursor(HttpContext context, RealtimeFamily family, out long? after)
    {
        after = null;
        var values = context.Request.Headers["Last-Event-ID"];
        if (values.Count > 1)
        {
            return false;
        }
        var value = values.ToString();
        if (value.Length == 0)
        {
            return true;
        }
        var prefix = family.Name + ":";
        if (!value.StartsWith(prefix, StringComparison.Ordinal) ||
            !long.TryParse(value.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
        {
            return false;
        }
        after = sequence;
        return true;
    }

    internal sealed record StreamRequest(RealtimeFamily Family, IReadOnlyCollection<string> Scopes,
        long? After, Func<RealtimeEvent, CancellationToken, Task<bool>> Deliver);

    internal sealed record StreamFrame(RealtimePosition? Position, string Kind, Action<Utf8JsonWriter> WritePayload);

    internal static async Task StreamAsync(HttpContext context, IRealtimeFanoutProvider provider, StreamRequest request)
    {
        using var admission = RealtimeNotificationSessionLimiter.TryOpen(context);
        if (admission is null)
        {
            return;
        }

        using var realtime = RealtimeStreamAdmission.TryOpen(context, request.Family, RealtimeStreamAdmission.SseTransport);
        if (realtime is null)
        {
            RealtimeStreamAdmission.WriteDraining(context.Response);
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, realtime.DrainingToken);
        var after = request.After ?? (await provider.GetWindowAsync(request.Family, lifetime.Token)
            .ConfigureAwait(false)).Head;
        var channel = Channel.CreateBounded<RealtimeDelivery>(256);
        await using var subscription = provider.Subscribe(new RealtimeSubscriptionRequest(
            request.Family, request.Scopes, after, new ClosingWriter(channel.Writer, lifetime)));
        await StartSseResponseAsync(context).ConfigureAwait(false);
        var pump = new StreamPumpContext { Context = context, Request = request, Realtime = realtime, Reader = channel.Reader };
        await RunStreamPumpAsync(pump, channel.Writer, (lifetime, reading.Token)).ConfigureAwait(false);
        await WriteServiceRestartAsync(context, realtime).ConfigureAwait(false);
    }

    private static async Task RunStreamPumpAsync(
        StreamPumpContext pump,
        ChannelWriter<RealtimeDelivery> writer,
        (CancellationTokenSource Lifetime, CancellationToken ReadingToken) tokens)
    {
        var heartbeat = HeartbeatAsync(writer, tokens.Lifetime.Token);
        try
        {
            await PumpDeliveriesAsync(pump, tokens.Lifetime.Token, tokens.ReadingToken).ConfigureAwait(false);
        }
        finally
        {
            await tokens.Lifetime.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    private sealed record StreamPumpContext
    {
        public required HttpContext Context { get; init; }

        public required StreamRequest Request { get; init; }

        public required IRealtimeStreamSession Realtime { get; init; }

        public required ChannelReader<RealtimeDelivery> Reader { get; init; }
    }

    private static async Task StartSseResponseAsync(HttpContext context)
    {
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-store, no-transform";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await context.Response.StartAsync(context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task PumpDeliveriesAsync(
        StreamPumpContext pump,
        CancellationToken lifetimeToken,
        CancellationToken readingToken)
    {
        try
        {
            await foreach (var delivery in pump.Reader.ReadAllAsync(readingToken).ConfigureAwait(false))
            {
                if (!await DeliverItemAsync(pump, delivery, lifetimeToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (readingToken.IsCancellationRequested)
        {
            // Cancellation, disconnect or the drain signal ends the stream normally.
        }
        catch (GeoprocessingAuthorizationException)
        {
            // Authorization changed after admission: close without sending another job frame.
            pump.Realtime.RecordRevocation();
        }
        catch (GeoprocessingNotFoundException)
        {
            // The job disappeared after admission: close without another frame.
        }
    }

    private static async Task<bool> DeliverItemAsync(
        StreamPumpContext pump,
        RealtimeDelivery delivery,
        CancellationToken lifetimeToken)
    {
        switch (delivery)
        {
            case RealtimeDelivery.Event item:
                if (!await pump.Request.Deliver(item.Value, lifetimeToken).ConfigureAwait(false))
                {
                    return false;
                }
                pump.Realtime.RecordDelivery(item.Value.CreatedAt);
                return true;
            case RealtimeDelivery.Reset reset:
                await WriteFrameAsync(pump.Context.Response, ResetFrame(pump.Request.Family, reset), lifetimeToken)
                    .ConfigureAwait(false);
                pump.Realtime.RecordReset(reset.Reason);
                return false;
            case RealtimeDelivery.Heartbeat:
                await pump.Context.Response.WriteAsync(": hb\n\n", lifetimeToken).ConfigureAwait(false);
                await pump.Context.Response.Body.FlushAsync(lifetimeToken).ConfigureAwait(false);
                return true;
            default:
                return true;
        }
    }

    private static StreamFrame ResetFrame(RealtimeFamily family, RealtimeDelivery.Reset reset)
        => new(new RealtimePosition(family, reset.Head), "reset", writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("reason", reset.Reason);
            writer.WriteNumber("head", reset.Head);
            writer.WriteEndObject();
        });

    // The drain signal ended the stream; tell the client when to reconnect, normally to another task.
    private static async Task WriteServiceRestartAsync(HttpContext context, IRealtimeStreamSession realtime)
    {
        if (!realtime.DrainingToken.IsCancellationRequested || context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await RealtimeStreamAdmission.WriteSseRetryAsync(context.Response, realtime, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client left, or the drain deadline aborted the connection first.
        }
    }

    internal static async Task WriteFrameAsync(HttpResponse response, StreamFrame frame, CancellationToken token)
    {
        using var payload = new MemoryStream();
        using (var writer = new Utf8JsonWriter(payload))
        {
            frame.WritePayload(writer);
        }
        var header = frame.Position is { } cursor ? $"id: {cursor}\nevent: {frame.Kind}\ndata: " : $"event: {frame.Kind}\ndata: ";
        await response.Body.WriteAsync(Encoding.UTF8.GetBytes(header), token).ConfigureAwait(false);
        await response.Body.WriteAsync(payload.GetBuffer().AsMemory(0, checked((int)payload.Length)), token).ConfigureAwait(false);
        await response.Body.WriteAsync("\n\n"u8.ToArray(), token).ConfigureAwait(false);
        await response.Body.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task HeartbeatAsync(ChannelWriter<RealtimeDelivery> writer, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                writer.TryWrite(RealtimeDelivery.Heartbeat.Instance);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Cancellation or disconnect ends the stream normally.
        }
    }

    private sealed class ClosingWriter(ChannelWriter<RealtimeDelivery> writer, CancellationTokenSource lifetime)
        : ChannelWriter<RealtimeDelivery>
    {
        public override bool TryWrite(RealtimeDelivery item) => writer.TryWrite(item);
        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
            => writer.WaitToWriteAsync(cancellationToken);
        public override bool TryComplete(Exception? error = null)
        {
            var completed = writer.TryComplete(error);
            if (error is not null)
            {
                lifetime.Cancel();
            }
            return completed;
        }
    }
}

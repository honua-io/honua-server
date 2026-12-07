// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Threading.Channels;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Events;
using Npgsql;

namespace Honua.Server.Features.Streaming;

// This task's one subscription to the features family (ADR-0085). Each change, committed by any
// task or directly in SQL, goes to the session manager, which filters and authorizes it per
// session. If the provider closes the subscription, it resumes after the last change it relayed,
// so nothing committed meanwhile is skipped.
internal sealed partial class FeatureStreamRealtimeRelay(
    IRealtimeFanoutProvider? provider,
    FeatureStreamSessionManager sessionManager,
    ILogger<FeatureStreamRealtimeRelay> logger) : BackgroundService
{
    internal static FeatureStreamRealtimeRelay Create(IServiceProvider services)
        => new(
            services.GetService<NpgsqlDataSource>() is null ? null : services.GetRequiredService<IRealtimeFanoutProvider>(),
            services.GetRequiredService<FeatureStreamSessionManager>(),
            services.GetRequiredService<ILogger<FeatureStreamRealtimeRelay>>());

    private const int Capacity = 4_096;
    private static readonly TimeSpan _retryDelay = TimeSpan.FromSeconds(1);

    private long? _relayed;
    private IRealtimeSubscription? _subscription;

    // The position the relay's current subscription has reached; 0 until it has read its start.
    internal long Position => Volatile.Read(ref _subscription)?.Position ?? 0;

    // True once the relay's subscription has finished replay and switched to live delivery.
    internal bool IsLive => Volatile.Read(ref _subscription) is Honua.Server.Features.Realtime.RealtimeSubscription { IsLive: true };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Hosts without a system database have no durable feature log to follow.
        if (provider is null)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RelayAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogRelayFailed(logger, _relayed ?? 0, exception);
                await Task.Delay(_retryDelay, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RelayAsync(CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<RealtimeDelivery>(
            new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        await using var subscription = provider!.Subscribe(
            new RealtimeSubscriptionRequest(RealtimeFamily.Features, [], _relayed, channel.Writer));
        Volatile.Write(ref _subscription, subscription);
        // While this subscription runs, sessions skip store reads they would only repeat; when it
        // ends or fails they read the store again until the next subscription is positioned.
        sessionManager.AttachRelay(() => subscription.Position);
        try
        {
            await RelayDeliveriesAsync(channel.Reader, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sessionManager.DetachRelay();
        }
    }

    private async Task RelayDeliveriesAsync(ChannelReader<RealtimeDelivery> reader, CancellationToken cancellationToken)
    {
        await foreach (var delivery in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            switch (delivery)
            {
                case RealtimeDelivery.Event { Value: var change }:
                    await RelayAsync(change, cancellationToken).ConfigureAwait(false);
                    break;
                case RealtimeDelivery.Reset reset:
                    LogRelayReset(logger, reset.Reason, reset.Head);
                    sessionManager.DisconnectForReplayGap();
                    _relayed = reset.Head;
                    break;
            }
        }
    }

    private async Task RelayAsync(RealtimeEvent change, CancellationToken cancellationToken)
    {
        var featureChange = change.Payload.Deserialize(FeatureChangeEventsJsonContext.Default.FeatureChangeEvent)
            ?? throw new JsonException($"Feature change {change.Sequence} has no payload.");
        if (await sessionManager.RefreshRoutabilityAsync(cancellationToken).ConfigureAwait(false))
        {
            sessionManager.Broadcast(FeatureStreamMessage.Data(
                FeatureStreamPublisher.ToEnvelope(featureChange),
                featureChange.GeometryEnvelope,
                featureChange.PropertiesJson));
            sessionManager.MarkRelayed(change.Sequence);
        }
        else
        {
            sessionManager.MarkUnrelayed(change.Sequence);
        }

        _relayed = change.Sequence;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The feature-stream relay failed after generation {Generation}; it resumes from there.")]
    private static partial void LogRelayFailed(ILogger logger, long generation, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The feature-stream relay was reset ({Reason}); it continues after generation {Head}.")]
    private static partial void LogRelayReset(ILogger logger, string reason, long head);
}

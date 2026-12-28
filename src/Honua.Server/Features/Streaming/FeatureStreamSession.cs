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

internal sealed class FeatureStreamSession : IDisposable
{
    private readonly FeatureStreamSessionManager _manager;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public FeatureStreamSession(
        Guid sessionId,
        ChannelReader<FeatureStreamMessage> reader,
        FeatureStreamSessionManager manager,
        CancellationToken disconnectToken)
    {
        SessionId = sessionId;
        Reader = reader;
        DisconnectToken = disconnectToken;
        _manager = manager;
    }

    public Guid SessionId { get; }

    public ChannelReader<FeatureStreamMessage> Reader { get; }

    public CancellationToken DisconnectToken { get; }

    // Only one socket send is in flight, and replay and the live drain share that lock.
    public SemaphoreSlim WriteLock => _writeLock;

    // Set when the shared realtime lifecycle closes this session for a task shutdown, so the
    // transport ends with a reconnect hint (SSE retry, WebSocket 1012) instead of a plain close.
    public bool ServiceRestart => Volatile.Read(ref _serviceRestart);

    // Transports check this between frames: SSE then ends with a retry frame, and WebSocket sends 1012
    // while still receiving (cancelling a pending receive or an in-flight write would abort the connection).
    public CancellationToken ServiceRestartToken => _serviceRestartSignal.Token;

    private readonly CancellationTokenSource _serviceRestartSignal = new();

    private bool _serviceRestart;

    private CancellationTokenRegistration _drainSignal;

    // The shared realtime lifecycle registration; null until attached.
    public IRealtimeStreamSession? Lifecycle { get; private set; }

    public void AttachLifecycle(IRealtimeStreamSession lifecycle)
    {
        Lifecycle = lifecycle;
        _manager.AttachLifecycle(SessionId, lifecycle);
        _drainSignal = lifecycle.DrainingToken.Register(RequestServiceRestart);
    }

    public void RequestServiceRestart()
    {
        Volatile.Write(ref _serviceRestart, true);
        _serviceRestartSignal.Cancel();
    }

    public void Dispose()
    {
        _drainSignal.Dispose();
        _serviceRestartSignal.Dispose();
        _manager.RemoveSession(SessionId, FeatureStreamDisconnectReason.ClientClosed);
        _writeLock.Dispose();
    }
}

internal readonly record struct FeatureStreamMessage
{
    public bool IsHeartbeat { get; init; }

    public FeatureStreamEnvelope Envelope { get; init; }

    public double[]? GeometryEnvelope { get; init; }

    public string? PropertiesJson { get; init; }

    public long SubscriptionGeneration { get; init; }

    public static FeatureStreamMessage Data(
        FeatureStreamEnvelope envelope,
        double[]? geometryEnvelope = null,
        string? propertiesJson = null) =>
        new()
        {
            IsHeartbeat = false,
            Envelope = envelope,
            GeometryEnvelope = geometryEnvelope,
            PropertiesJson = propertiesJson
        };

    public static FeatureStreamMessage Heartbeat() =>
        new() { IsHeartbeat = true };
}

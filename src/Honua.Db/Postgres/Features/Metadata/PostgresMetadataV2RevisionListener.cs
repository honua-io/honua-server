// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Metadata;

internal sealed record PostgresMetadataV2RevisionListenerOptions
{
    internal const string DefaultApplicationName = "honua-metadata-v2-listener";

    internal TimeSpan ReconnectBaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    internal TimeSpan ReconnectMaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    internal Random? Jitter { get; init; }

    internal ILogger Logger { get; init; } = NullLogger.Instance;
}

internal sealed partial class PostgresMetadataV2RevisionListener : IAsyncDisposable
{
    private readonly string? _listenerConnectionString;
    private readonly MetadataV2RevisionRefreshCoalescer _coalescer;
    private readonly PostgresMetadataV2RevisionListenerOptions _options;
    private readonly ILogger _logger;
    private readonly TaskCompletionSource _initialConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile bool _connected;
    private long _reconnects;
    private int _processId;

    private PostgresMetadataV2RevisionListener(
        string? listenerConnectionString,
        MetadataV2RevisionRefreshCoalescer coalescer,
        PostgresMetadataV2RevisionListenerOptions options)
    {
        _listenerConnectionString = listenerConnectionString;
        _coalescer = coalescer;
        _options = options;
        _logger = options.Logger;
    }

    internal bool IsConnected => _connected;

    internal long Reconnects => Interlocked.Read(ref _reconnects);

    internal int ProcessId => Volatile.Read(ref _processId);

    internal Task InitialConnectedTask => _initialConnected.Task;

    internal static PostgresMetadataV2RevisionListener Create(
        string? connectionString,
        MetadataV2RevisionRefreshCoalescer coalescer,
        PostgresMetadataV2RevisionListenerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(coalescer);
        var effectiveOptions = options ?? new PostgresMetadataV2RevisionListenerOptions();
        var listenerConnectionString = TryBuildListenerConnectionString(connectionString, effectiveOptions.Logger);
        return new PostgresMetadataV2RevisionListener(
            listenerConnectionString,
            coalescer,
            effectiveOptions);
    }

    internal static string? TryBuildListenerConnectionString(string? connectionString, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Pooling = false,
                KeepAlive = 15,
                TcpKeepAlive = true,
                Multiplexing = false,
                ApplicationName = PostgresMetadataV2RevisionListenerOptions.DefaultApplicationName,
            };
        }
        catch (ArgumentException ex)
        {
            LogUnusableConnectionString(logger, ex);
            return null;
        }

        if (builder.Host?.Contains(".proxy-", StringComparison.OrdinalIgnoreCase) == true)
        {
            LogProxyHostFallback(logger);
            return null;
        }

        return builder.ConnectionString;
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_listenerConnectionString is null)
        {
            _initialConnected.TrySetResult();
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var drainTask = _coalescer.RunAsync(linkedCts.Token);
        try
        {
            await RunListenLoopAsync(linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            SetDisconnected();
            await linkedCts.CancelAsync().ConfigureAwait(false);
            await drainTask.ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        _coalescer.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task RunListenLoopAsync(CancellationToken cancellationToken)
    {
        var state = new ReconnectState(_options.Jitter ?? Random.Shared);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ListenUntilFailureAsync(() => HandleConnected(state), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!await HandleDisconnectAsync(state, ex, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
    }

    private void HandleConnected(ReconnectState state)
    {
        var reconnecting = state.HasEverConnected || state.FailedAttempts > 0;
        state.HasEverConnected = true;
        state.FailedAttempts = 0;
        _initialConnected.TrySetResult();
        if (reconnecting)
        {
            Interlocked.Increment(ref _reconnects);
            LogReconnected(_logger);
        }

        // Always schedule catch-up after establishing LISTEN so any publish committed
        // while the cache was populated before LISTEN completed is converged immediately.
        _coalescer.EnqueueReconnectRefresh();
    }

    private async Task<bool> HandleDisconnectAsync(
        ReconnectState state,
        Exception exception,
        CancellationToken cancellationToken)
    {
        SetDisconnected();
        state.FailedAttempts++;
        var delay = StartupDatabaseResilience.GetRetryDelay(
            state.FailedAttempts,
            _options.ReconnectBaseDelay,
            _options.ReconnectMaxDelay,
            state.Jitter);
        LogDisconnected(_logger, delay, exception);
        return await DelayReconnectAsync(delay, cancellationToken).ConfigureAwait(false);
    }

    private sealed class ReconnectState(Random jitter)
    {
        public Random Jitter { get; } = jitter;

        public int FailedAttempts { get; set; }

        public bool HasEverConnected { get; set; }
    }

    private async Task ListenUntilFailureAsync(Action onConnected, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_listenerConnectionString);
        connection.Notification += (_, args) =>
        {
            if (MetadataV2RevisionNotification.ParseOrNull(args.Payload) is { } notification)
            {
                _coalescer.EnqueueNotification(notification);
            }
        };

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (var listen = new NpgsqlCommand($"LISTEN {MetadataV2RevisionNotification.ChannelName};", connection))
        {
            _ = await listen.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        Volatile.Write(ref _processId, connection.ProcessID);
        _connected = true;
        onConnected();

        while (!cancellationToken.IsCancellationRequested)
        {
            await connection.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void SetDisconnected()
    {
        _connected = false;
        Volatile.Write(ref _processId, 0);
    }

    private static async Task<bool> DelayReconnectAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "MetadataV2 PostgreSQL LISTEN/NOTIFY listener disabled because the database host is a connection proxy; falling back to TTL polling.")]
    private static partial void LogProxyHostFallback(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "MetadataV2 PostgreSQL LISTEN/NOTIFY listener disabled because the connection string could not be parsed; falling back to TTL polling.")]
    private static partial void LogUnusableConnectionString(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "MetadataV2 PostgreSQL LISTEN/NOTIFY listener disconnected; falling back to TTL polling and reconnecting in {Delay}.")]
    private static partial void LogDisconnected(ILogger logger, TimeSpan delay, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "MetadataV2 PostgreSQL LISTEN/NOTIFY listener reconnected; scheduling snapshot catch-up refresh.")]
    private static partial void LogReconnected(ILogger logger);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Features.Metadata;

internal sealed partial class MetadataV2RevisionRefreshCoalescer : IDisposable
{
    private readonly MetadataV2GraphSnapshotCache _cache;
    private readonly MetadataV2RevisionScope _scope;
    private readonly Func<CancellationToken, ValueTask<MetadataV2GraphSnapshot>> _loadSnapshotAsync;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wakeup = new(0, 1);

    private MetadataV2RevisionNotification? _pending;
    private bool _forceRefresh;
    private bool _signaled;
    private int _disposed;

    internal MetadataV2RevisionRefreshCoalescer(
        MetadataV2GraphSnapshotCache cache,
        MetadataV2RevisionScope scope,
        Func<CancellationToken, ValueTask<MetadataV2GraphSnapshot>> loadSnapshotAsync)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _loadSnapshotAsync = loadSnapshotAsync ?? throw new ArgumentNullException(nameof(loadSnapshotAsync));
    }

    internal ILogger Logger { get; init; } = NullLogger.Instance;

    internal void EnqueueNotification(MetadataV2RevisionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!notification.MatchesScope(_scope) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var shouldRelease = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _pending = Merge(_pending, notification);
            if (!_signaled)
            {
                _signaled = true;
                shouldRelease = true;
            }
        }

        if (shouldRelease)
        {
            ReleaseWakeup();
        }
    }

    internal void EnqueueReconnectRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var shouldRelease = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _forceRefresh = true;
            if (!_signaled)
            {
                _signaled = true;
                shouldRelease = true;
            }
        }

        if (shouldRelease)
        {
            ReleaseWakeup();
        }
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _wakeup.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await DrainPendingAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            _pending = null;
            _forceRefresh = false;
            _signaled = false;
        }

        _wakeup.Dispose();
    }

    private async Task DrainPendingAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var next = DequeuePending();
            if (next is null)
            {
                return;
            }

            if (_cache.IsEnabled && ShouldRefresh(next.Value))
            {
                await ExecuteRefreshAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private PendingRefresh? DequeuePending()
    {
        lock (_gate)
        {
            if (_pending is null && !_forceRefresh)
            {
                _signaled = false;
                return null;
            }

            var next = new PendingRefresh(
                _pending,
                _forceRefresh ? RefreshTrigger.Reconnect : RefreshTrigger.Notification);
            _pending = null;
            _forceRefresh = false;
            return next;
        }
    }

    private async Task ExecuteRefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            var refreshed = await _cache.RefreshAsync(
                _scope.Environment,
                _loadSnapshotAsync,
                cancellationToken).ConfigureAwait(false);
            LogSnapshotRefreshed(Logger, _scope.Environment, refreshed.Graph.Revision);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown in progress; exit drain loop cleanly.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Drop any stale cached snapshot so readers fall back to on-demand reload / TTL.
            _cache.Invalidate(_scope.Environment);
            LogRefreshFailed(Logger, _scope.Environment, ex);
        }
    }

    private bool ShouldRefresh(PendingRefresh pending)
    {
        var inspection = _cache.InspectCachedSlot(_scope.Environment);
        if (inspection.Status == MetadataV2CacheSlotStatus.Empty)
        {
            return false;
        }

        // An in-flight on-demand or TTL load may have started before the committed NOTIFY;
        // refresh the slot so the post-commit revision replaces it instead of dropping the event.
        if (inspection.Status == MetadataV2CacheSlotStatus.Loading
            || pending.Trigger == RefreshTrigger.Reconnect)
        {
            return true;
        }

        return pending.Notification is not null && pending.Notification.RequiresRefresh(inspection.Snapshot);
    }

    private enum RefreshTrigger
    {
        Notification,
        Reconnect,
    }

    private readonly record struct PendingRefresh(
        MetadataV2RevisionNotification? Notification,
        RefreshTrigger Trigger);

    private static MetadataV2RevisionNotification Merge(
        MetadataV2RevisionNotification? existing,
        MetadataV2RevisionNotification incoming)
    {
        if (existing is null)
        {
            return incoming;
        }

        if (incoming.Kind == MetadataV2RevisionChangeKind.Activate)
        {
            return incoming;
        }

        if (existing.Kind == MetadataV2RevisionChangeKind.Activate && incoming.Revision <= existing.Revision)
        {
            return existing;
        }

        return incoming.Revision >= existing.Revision ? incoming : existing;
    }

    private void ReleaseWakeup()
    {
        try
        {
            _ = _wakeup.Release();
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently with shutdown.
        }
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Refreshed MetadataV2 snapshot cache for environment {Environment} to revision {Revision} via PostgreSQL LISTEN/NOTIFY.")]
    private static partial void LogSnapshotRefreshed(ILogger logger, string environment, long revision);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to refresh MetadataV2 snapshot cache for environment {Environment} after revision notification; invalidated cache to fall back to on-demand reload.")]
    private static partial void LogRefreshFailed(ILogger logger, string environment, Exception exception);
}

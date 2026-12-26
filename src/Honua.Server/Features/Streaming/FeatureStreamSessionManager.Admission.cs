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
    public async ValueTask<bool> RefreshRoutabilityAsync(CancellationToken cancellationToken = default)
    {
        if (_serviceScopeFactory is null || _routabilityGuard is null)
        {
            return true;
        }

        var now = Environment.TickCount64;
        if (CanReuseRoutabilityRefresh(now))
        {
            return Volatile.Read(ref _lastRoutabilityRefreshSucceeded) != 0;
        }

        await _routabilityRefreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        var throttleNextRefresh = true;
        try
        {
            now = Environment.TickCount64;
            if (CanReuseRoutabilityRefresh(now))
            {
                return Volatile.Read(ref _lastRoutabilityRefreshSucceeded) != 0;
            }

            await _routabilityGuard.RefreshAsync(
                ReadScopedMetadataAsync,
                cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _lastRoutabilityRefreshSucceeded, 1);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throttleNextRefresh = false;
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Volatile.Write(ref _lastRoutabilityRefreshSucceeded, 0);
            FeatureStreamLog.RoutabilityRefreshFailed(_logger, ex);
            return false;
        }
        finally
        {
            if (throttleNextRefresh)
            {
                Volatile.Write(
                    ref _nextRoutabilityRefreshTimestamp,
                    Environment.TickCount64 + (long)RoutabilityRefreshInterval.TotalMilliseconds);
            }

            _routabilityRefreshGate.Release();
        }
    }

    // A layer the refresh denies, or that cannot be re-resolved, ends the session, and policy is read once per tick.
    public async Task RefreshSubscriberSecurityAsync(CancellationToken cancellationToken = default)
    {
        var work = new List<(Guid SessionId, SessionEntry Entry, SessionEntry.SubscriberSecuritySnapshot Subscription)>();
        foreach (var (sessionId, entry) in _sessions)
        {
            foreach (var security in entry.GetRefreshableSubscriberSecurities())
            {
                work.Add((sessionId, entry, security));
            }
        }

        if (work.Count == 0)
        {
            return;
        }

        var timeout = _options.Value.SubscriberPolicyRefreshInterval;
        await Parallel.ForEachAsync(
            work,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = SubscriberSecurityRefreshParallelism
            },
            async (item, token) =>
            {
                if (!_sessions.ContainsKey(item.SessionId) || !item.Entry.IsCurrentSubscription(item.Subscription))
                {
                    return;
                }

                StreamSubscriberSecurityRefreshOutcome outcome;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(timeout);
                try
                {
                    outcome = await item.Subscription.Security.RefreshAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Fail closed: the filter already denies every route, and the session ends.
                    if (item.Entry.IsCurrentSubscription(item.Subscription)
                        && TryRemoveSession(item.SessionId, FeatureStreamDisconnectReason.PolicyRevoked))
                    {
                        FeatureStreamLog.SubscriberPolicyRefreshFailed(_logger, item.SessionId, ex);
                    }

                    return;
                }

                if (outcome == StreamSubscriberSecurityRefreshOutcome.Revoked &&
                    item.Entry.IsCurrentSubscription(item.Subscription) &&
                    TryRemoveSession(item.SessionId, FeatureStreamDisconnectReason.PolicyRevoked))
                {
                    FeatureStreamLog.SubscriberAccessRevoked(_logger, item.SessionId);
                }
            }).ConfigureAwait(false);
    }

    private bool CanReuseRoutabilityRefresh(long now)
    {
        if (now >= Volatile.Read(ref _nextRoutabilityRefreshTimestamp))
        {
            return false;
        }

        return Volatile.Read(ref _lastRoutabilityRefreshSucceeded) == 0 || _routabilityGuard!.HasValidState;
    }

    private async ValueTask<MetadataV2GraphSnapshot> ReadScopedMetadataAsync(CancellationToken cancellationToken)
    {
        await using var scope = _serviceScopeFactory!.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        return await provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }

    private void UpdateGaugeSnapshot()
        => _metrics.RecordGaugeSnapshot(Volatile.Read(ref _activeSessionCount));

    public void RecordReplayEventsDelivered(string transport, long count)
        => _metrics.RecordReplayEventsDelivered(transport, count);

    public FeatureStreamSession CreateSession(string transport, string? clientLabel)
        => CreateSession(transport, clientLabel, filter: null);

    public FeatureStreamSession CreateSession(string transport, string? clientLabel, StreamSubscriptionFilter? filter = null)
        => TryCreateSession(transport, clientLabel, filter)
            ?? throw new InvalidOperationException(
                $"Feature stream session limit of {_options.Value.MaxConcurrentSessions} concurrent sessions reached.");

    public FeatureStreamSession? TryCreateSession(
        string transport,
        string? clientLabel,
        StreamSubscriptionFilter? filter = null,
        bool addDefaultSubscription = true,
        string? admissionPartition = null)
    {
        admissionPartition ??= "anonymous";
        var opts = _options.Value;
        if (!TryReserveSessionSlot(admissionPartition, opts))
        {
            _metrics.RecordSessionRejected();
            return null;
        }

        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<FeatureStreamMessage>(new BoundedChannelOptions(opts.MaxBufferPerConnection)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = true
        });
        var cts = new CancellationTokenSource();
        var entry = new SessionEntry(id, channel, cts, DateTimeOffset.UtcNow, clientLabel, transport, filter, addDefaultSubscription, admissionPartition);
        if (!_sessions.TryAdd(id, entry))
        {
            ReleaseSessionSlot(admissionPartition);
            cts.Dispose();
            throw new InvalidOperationException("Failed to register feature stream session.");
        }

        FeatureStreamLog.SessionCreated(_logger, id, transport);
        _metrics.RecordSessionOpened(transport);
        UpdateGaugeSnapshot();
        return new FeatureStreamSession(id, channel.Reader, this, cts.Token);
    }

    internal const string AnonymousClientPartitionPrefix = "anonymous:";

    private bool TryReserveSessionSlot(string partition, FeatureStreamOptions opts)
    {
        lock (_admissionLock)
        {
            var count = _partitionSessionCounts.GetValueOrDefault(partition);
            var anonymousClient = partition.StartsWith(AnonymousClientPartitionPrefix, StringComparison.Ordinal);
            var partitionLimit = anonymousClient
                ? Math.Min(opts.MaxAnonymousSessionsPerClient, opts.MaxConcurrentSessions)
                : opts.MaxConcurrentSessions;
            if (count >= partitionLimit
                || _activeSessionCount >= MaxNodeSessions
                || (anonymousClient && _anonymousClientSessionCount >= opts.MaxConcurrentSessions))
            {
                return false;
            }

            _partitionSessionCounts[partition] = count + 1;
            _anonymousClientSessionCount += anonymousClient ? 1 : 0;
            Interlocked.Increment(ref _activeSessionCount);
            return true;
        }
    }

    private void ReleaseSessionSlot(string partition)
    {
        lock (_admissionLock)
        {
            if (!_partitionSessionCounts.TryGetValue(partition, out var count))
            {
                return;
            }

            if (count == 1)
            {
                _partitionSessionCounts.Remove(partition);
            }
            else
            {
                _partitionSessionCounts[partition] = count - 1;
            }

            _anonymousClientSessionCount -= partition.StartsWith(AnonymousClientPartitionPrefix, StringComparison.Ordinal) ? 1 : 0;
            Interlocked.Decrement(ref _activeSessionCount);
        }
    }

    // Overflow inside the grace window is dropped without a disconnect.
    public void MarkDrainStarted(Guid sessionId, long minimumGrace = 0)
    {
        if (_sessions.TryGetValue(sessionId, out var entry))
        {
            // Set grace BEFORE the flag so concurrent Broadcast sees it immediately.
            var currentCount = entry.Channel.Reader.CanCount ? entry.Channel.Reader.Count : 0;
            entry.SetDrainGrace(Math.Max(currentCount, minimumGrace));
            entry.DrainStarted = true;
        }
    }

    public void ClearDrainGrace(Guid sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var entry))
        {
            entry.SetDrainGrace(0);
        }
    }

    public void RemoveSession(Guid sessionId, FeatureStreamDisconnectReason reason)
        => TryRemoveSession(sessionId, reason);

    private bool TryRemoveSession(Guid sessionId, FeatureStreamDisconnectReason reason)
    {
        if (!_sessions.TryRemove(sessionId, out var entry))
        {
            return false;
        }

        ReleaseSessionSlot(entry.AdmissionPartition);
        FeatureStreamLog.SessionRemoved(_logger, sessionId, reason);
        _metrics.RecordSessionClosed(entry.Transport, reason);
        if (reason == FeatureStreamDisconnectReason.SlowConsumer)
        {
            _metrics.RecordSlowConsumerDrop(entry.Transport);
            entry.Lifecycle?.RecordReset(RealtimeResetReasons.SlowConsumer);
        }
        else if (reason == FeatureStreamDisconnectReason.PolicyRevoked)
        {
            entry.Lifecycle?.RecordRevocation();
        }

        UpdateGaugeSnapshot();
        entry.Cts.Cancel();
        entry.Cts.Dispose();
        return true;
    }

    // A reset means the relay skipped an interval. Close current sessions before later cursors
    // can reach them; reconnecting with their last delivered cursor invokes durable gap recovery.
    internal void DisconnectForReplayGap()
    {
        foreach (var sessionId in _sessions.Keys)
        {
            RemoveSession(sessionId, FeatureStreamDisconnectReason.ServerShutdown);
        }
    }

    // Delivers to this task's sessions; every task receives each change from the change log.
}

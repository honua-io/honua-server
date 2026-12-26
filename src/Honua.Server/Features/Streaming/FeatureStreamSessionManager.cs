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

internal sealed partial class FeatureStreamSessionManager : IDisposable
{
    internal const string DefaultSubscriptionId = "default";
    private static readonly TimeSpan RoutabilityRefreshInterval = TimeSpan.FromSeconds(1);
    private const int RecentEventIdCapacity = 128;
    private const int SubscriberSecurityRefreshParallelism = 8;

    private readonly ConcurrentDictionary<Guid, SessionEntry> _sessions = new();
    private readonly IOptions<FeatureStreamOptions> _options;
    private readonly ILogger<FeatureStreamSessionManager> _logger;
    private readonly FeatureStreamMetrics _metrics;
    private readonly FeatureStreamRoutabilityGuard? _routabilityGuard;
    private readonly IServiceScopeFactory? _serviceScopeFactory;
    private readonly SemaphoreSlim _routabilityRefreshGate = new(1, 1);
    private int _activeSessionCount;
    private int _anonymousClientSessionCount;
    private readonly object _admissionLock = new();
    private readonly Dictionary<string, int> _partitionSessionCounts = new(StringComparer.Ordinal);
    private long _slowConsumerDrops;
    private long _heartbeatsSent;
    private long _nextRoutabilityRefreshTimestamp;
    private int _lastRoutabilityRefreshSucceeded = 1;

    public FeatureStreamSessionManager(
        IOptions<FeatureStreamOptions> options,
        ILogger<FeatureStreamSessionManager> logger,
        FeatureStreamMetrics metrics,
        FeatureStreamRoutabilityGuard? routabilityGuard = null,
        IServiceScopeFactory? serviceScopeFactory = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _routabilityGuard = routabilityGuard;
        _serviceScopeFactory = serviceScopeFactory;
    }

    public long SlowConsumerDrops => Interlocked.Read(ref _slowConsumerDrops);

    public long HeartbeatsSent => Interlocked.Read(ref _heartbeatsSent);

    public int SessionCount => Volatile.Read(ref _activeSessionCount);

    public int MaxConcurrentSessions => _options.Value.MaxConcurrentSessions;

    public int MaxNodeSessions => Math.Max(_options.Value.MaxNodeSessions, _options.Value.MaxConcurrentSessions);

    public int AnonymousClientSessionCount
    {
        get
        {
            lock (_admissionLock)
            {
                return _anonymousClientSessionCount;
            }
        }
    }

    public int MaximumPartitionSessionCount
    {
        get
        {
            lock (_admissionLock)
            {
                return _partitionSessionCounts.Count == 0 ? 0 : _partitionSessionCounts.Values.Max();
            }
        }
    }


    public void Dispose()
    {
        foreach (var id in _sessions.Keys)
        {
            if (_sessions.TryRemove(id, out var entry))
            {
                entry.Cts.Cancel();
                entry.Cts.Dispose();
            }
        }

        lock (_admissionLock)
        {
            _partitionSessionCounts.Clear();
            Interlocked.Exchange(ref _activeSessionCount, 0);
            _anonymousClientSessionCount = 0;
        }
    }

    internal readonly record struct SubscriptionMatch(string SubscriptionId, long Generation, FeatureStreamEnvelope? Envelope = null);

    internal readonly record struct PollableSubscription(
        string SubscriptionId,
        long Generation,
        StreamSubscriptionFilter? Filter,
        long LastPolledCursor,
        FeatureStreamDeliveredCursorWindow? DeliveredWindow = null);
}

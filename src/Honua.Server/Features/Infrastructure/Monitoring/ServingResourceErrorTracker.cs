// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace Honua.Infrastructure.Monitoring;

internal sealed record ServingResourceKey(string ServiceName, string? LayerId);

internal readonly record struct ServingRequestOutcome(int StatusCode)
{
    public bool DatabaseUnreachable { get; init; }
}

internal sealed record ServingResourceErrorSnapshot
{
    public required ServingResourceKey Resource { get; init; }

    public required long RequestCount { get; init; }

    public required long ServerErrorCount { get; init; }

    public long DatabaseOutageErrorCount { get; init; }

    // A failover ends within about two minutes, and its report can arrive after the errors it caused.
    public bool DatabaseOutageIsBrief { get; init; }

    public required DateTimeOffset LastObservedAt { get; init; }

    public ServingResourceErrorSnapshot WithoutDatabaseOutage() => this with
    {
        RequestCount = RequestCount - DatabaseOutageErrorCount,
        ServerErrorCount = ServerErrorCount - DatabaseOutageErrorCount,
    };
}

// Bounded in-process tracker for per-service and per-layer 5xx errors so operations findings can
// name the specific failing layer without adding high-cardinality tags to exported metrics.
internal sealed class ServingResourceErrorTracker
{
    private const int MaxTrackedResources = 256;
    private static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BriefDatabaseOutage = TimeSpan.FromMinutes(3);
    private readonly ConcurrentDictionary<ServingResourceKey, Bucket> _buckets = new();

    internal static ServingResourceErrorTracker Shared { get; } = new();

    internal void Record(PathString path, ServingRequestOutcome outcome, DateTimeOffset now)
    {
        // Ignore 4xx responses (especially 404 probes) so random invalid URLs cannot exhaust tracker slots.
        if (outcome.StatusCode is >= StatusCodes.Status400BadRequest and < StatusCodes.Status500InternalServerError)
        {
            return;
        }

        if (TryExtractResource(path.Value) is not { } key)
        {
            return;
        }

        if (!_buckets.TryGetValue(key, out var bucket))
        {
            if (_buckets.Count >= MaxTrackedResources)
            {
                return;
            }

            bucket = _buckets.GetOrAdd(key, _ => new Bucket(now));
        }

        bucket.Record(outcome, now);
    }

    internal IReadOnlyList<ServingResourceErrorSnapshot> ReadSnapshots(DateTimeOffset now)
    {
        var cutoff = now - WindowDuration;
        var results = new List<ServingResourceErrorSnapshot>();
        foreach (var (key, bucket) in _buckets)
        {
            var read = bucket.ReadState(cutoff);
            if (read.Snapshot is { } active)
            {
                results.Add(active with { Resource = key });
                continue;
            }

            if (read.Expired)
            {
                _buckets.TryRemove(key, out _);
            }
        }

        return results;
    }

    internal void Clear() => _buckets.Clear();

    internal static ServingResourceKey? TryExtractResource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 4 && segments[0].Equals("rest", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("services", StringComparison.OrdinalIgnoreCase))
        {
            return ExtractGeoServicesResource(segments);
        }

        if (segments.Length >= 4 && segments[0].Equals("ogc", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("collections", StringComparison.OrdinalIgnoreCase))
        {
            return new ServingResourceKey(segments[1], segments[3]);
        }

        if (segments.Length >= 2 && segments[0].Equals("collections", StringComparison.OrdinalIgnoreCase))
        {
            return new ServingResourceKey("collections", segments[1]);
        }

        return null;
    }

    private static ServingResourceKey? ExtractGeoServicesResource(string[] segments)
    {
        var serviceIndex = 2;
        if (segments.Length >= 5 && IsServiceType(segments[4]))
        {
            serviceIndex = 3;
        }

        var typeIndex = serviceIndex + 1;
        if (typeIndex >= segments.Length || !IsServiceType(segments[typeIndex]))
        {
            return null;
        }

        var serviceName = serviceIndex == 3 ? $"{segments[2]}/{segments[3]}" : segments[2];
        var layerId = typeIndex + 1 < segments.Length && int.TryParse(segments[typeIndex + 1], out _)
            ? segments[typeIndex + 1]
            : null;
        return new ServingResourceKey(serviceName, layerId);
    }

    private static bool IsServiceType(string value)
        => value.Equals("FeatureServer", StringComparison.OrdinalIgnoreCase)
            || value.Equals("MapServer", StringComparison.OrdinalIgnoreCase)
            || value.Equals("ImageServer", StringComparison.OrdinalIgnoreCase)
            || value.Equals("VectorTileServer", StringComparison.OrdinalIgnoreCase)
            || value.Equals("GPServer", StringComparison.OrdinalIgnoreCase);

    private sealed class BucketRead
    {
        public ServingResourceErrorSnapshot? Snapshot { get; init; }

        public bool Expired { get; init; }

        public static BucketRead Empty() => new();

        public static BucketRead ExpiredEntry() => new() { Expired = true };
    }

    private sealed class Bucket(DateTimeOffset startedAt)
    {
        private readonly Lock _gate = new();
        private DateTimeOffset _windowStart = startedAt;
        private DateTimeOffset _lastObservedAt = startedAt;
        private long _requests;
        private long _errors;
        private long _outageErrors;
        private DateTimeOffset _firstOutageErrorAt;
        private DateTimeOffset _lastOutageErrorAt;
        private bool _answeredSinceOutage = true;

        public void Record(ServingRequestOutcome outcome, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (now - _windowStart >= WindowDuration)
                {
                    _windowStart = now;
                    _requests = 0;
                    _errors = 0;
                    _outageErrors = 0;
                }

                _requests++;
                if (outcome.StatusCode >= StatusCodes.Status500InternalServerError)
                {
                    _errors++;
                    if (outcome.DatabaseUnreachable)
                    {
                        _outageErrors++;
                        if (_answeredSinceOutage && now - _lastOutageErrorAt > BriefDatabaseOutage)
                        {
                            _firstOutageErrorAt = now;
                        }

                        _lastOutageErrorAt = now;
                        _answeredSinceOutage = false;
                    }
                }
                else
                {
                    _answeredSinceOutage = true;
                }

                _lastObservedAt = now;
            }
        }

        public BucketRead ReadState(DateTimeOffset cutoff)
        {
            lock (_gate)
            {
                if (_lastObservedAt < cutoff)
                {
                    return BucketRead.ExpiredEntry();
                }

                if (_requests == 0)
                {
                    return BucketRead.Empty();
                }

                return new BucketRead
                {
                    Snapshot = new ServingResourceErrorSnapshot
                    {
                        Resource = new ServingResourceKey(string.Empty, null),
                        RequestCount = _requests,
                        ServerErrorCount = _errors,
                        DatabaseOutageErrorCount = _outageErrors,
                        DatabaseOutageIsBrief = _lastOutageErrorAt - _firstOutageErrorAt < BriefDatabaseOutage,
                        LastObservedAt = _lastObservedAt,
                    },
                };
            }
        }
    }
}

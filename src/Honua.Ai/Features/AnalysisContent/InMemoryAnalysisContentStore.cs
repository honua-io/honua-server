// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.AnalysisContent;
using Honua.Core.Features.AnalysisContent.Abstractions;
using Honua.Core.Features.AnalysisContent.Domain;

namespace Honua.Ai.AnalysisContent;

internal sealed class InMemoryAnalysisContentStore : IAnalysisContentStore
{
    private const int MaxItems = 10_000;
    private const int MaxVersionsPerItem = 500;
    private const int MaxArtifacts = 10_000;
    private const int ArtifactSweepThreshold = 256;

    private readonly ConcurrentDictionary<string, AnalysisContentItem> _items = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SortedDictionary<int, AnalysisContentVersion>> _versions =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ResultArtifactRecord> _artifacts = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;

    public InMemoryAnalysisContentStore(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public Task<AnalysisContentItem> CreateItemAsync(
        AnalysisContentItem item,
        AnalysisContentVersion version,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(version);
        AnalysisContentRasterSourcePolicy.EnsureRasterSourcesCanPersist(version);

        lock (_gate)
        {
            if (_items.ContainsKey(item.ItemId))
            {
                throw new AnalysisContentStoreConflictException("Analysis content item already exists.");
            }

            if (_items.Count >= MaxItems)
            {
                throw new InvalidOperationException("In-memory analysis content store item capacity reached.");
            }

            _items[item.ItemId] = item;
            _versions[item.ItemId] = new SortedDictionary<int, AnalysisContentVersion>
            {
                [version.Version] = version
            };
        }

        return Task.FromResult(item);
    }

    public Task<AnalysisContentItem?> GetItemAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
        _items.TryGetValue(itemId, out var item);
        return Task.FromResult(item);
    }

    public Task<AnalysisContentVersion> AddVersionAsync(
        string itemId,
        AnalysisContentVersion version,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        AnalysisContentRasterSourcePolicy.EnsureRasterSourcesCanPersist(version);

        lock (_gate)
        {
            if (!_items.TryGetValue(itemId, out var item))
            {
                throw new KeyNotFoundException("Analysis content item was not found.");
            }

            if (!_versions.TryGetValue(itemId, out var versions))
            {
                versions = new SortedDictionary<int, AnalysisContentVersion>();
                _versions[itemId] = versions;
            }

            EnsureVersionCapacity(versions, version.Version);
            versions[version.Version] = version;
            _items[itemId] = item with
            {
                CurrentVersion = version.Version,
                CurrentVersionId = version.VersionId,
                UpdatedAt = version.CreatedAt
            };
        }

        return Task.FromResult(version);
    }

    private static void EnsureVersionCapacity(SortedDictionary<int, AnalysisContentVersion> versions, int versionNumber)
    {
        if (versions.ContainsKey(versionNumber))
        {
            throw new AnalysisContentStoreConflictException("Analysis content version already exists.");
        }

        if (versions.Count >= MaxVersionsPerItem)
        {
            throw new InvalidOperationException("In-memory analysis content store version capacity reached.");
        }
    }

    public Task<AnalysisContentVersion?> GetVersionAsync(
        string itemId,
        int? version = null,
        CancellationToken cancellationToken = default)
    {
        if (!_versions.TryGetValue(itemId, out var versions))
        {
            return Task.FromResult<AnalysisContentVersion?>(null);
        }

        AnalysisContentVersion? resolved;
        lock (_gate)
        {
            if (versions.Count == 0)
            {
                return Task.FromResult<AnalysisContentVersion?>(null);
            }

            resolved = version.HasValue
                ? versions.GetValueOrDefault(version.Value)
                : versions.LastOrDefault().Value;
        }

        return Task.FromResult(resolved);
    }

    public Task<IReadOnlyList<AnalysisContentVersion>> ListVersionsAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
        if (!_versions.TryGetValue(itemId, out var versions))
        {
            return Task.FromResult<IReadOnlyList<AnalysisContentVersion>>(Array.Empty<AnalysisContentVersion>());
        }

        AnalysisContentVersion[] snapshot;
        lock (_gate)
        {
            snapshot = versions.Values.ToArray();
        }

        return Task.FromResult<IReadOnlyList<AnalysisContentVersion>>(snapshot);
    }

    public Task<bool> TryAbandonVersionAsync(
        string itemId,
        int version,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_versions.TryGetValue(itemId, out var versions) || !versions.Remove(version))
            {
                return Task.FromResult(false);
            }

            if (_items.TryGetValue(itemId, out var item) && item.CurrentVersion == version && versions.Count > 0)
            {
                var latest = versions.Last().Value;
                _items[itemId] = item with
                {
                    CurrentVersion = latest.Version,
                    CurrentVersionId = latest.VersionId,
                    UpdatedAt = _timeProvider.GetUtcNow()
                };
            }
        }

        return Task.FromResult(true);
    }

    public Task<AnalysisContentItemPage> ListItemsAsync(
        AnalysisContentItemQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        AnalysisContentItem[] snapshot;
        lock (_gate)
        {
            snapshot = _items.Values.ToArray();
        }

        var lifecycle = query.Lifecycle ?? AnalysisContentLifecycle.Active;
        var filtered = snapshot
            .Where(item => item.Lifecycle == lifecycle)
            .Where(item => query.Kind is null || item.Kind == query.Kind.Value)
            .OrderByDescending(item => item.UpdatedAt)
            .ThenBy(item => item.ItemId, StringComparer.Ordinal)
            .ToArray();

        var page = filtered
            .Skip(query.Offset)
            .Take(query.Limit)
            .ToArray();

        return Task.FromResult(new AnalysisContentItemPage
        {
            Items = page,
            TotalCount = filtered.Length
        });
    }

    public Task<ResultArtifactRecord> UpsertArtifactAsync(
        ResultArtifactRecord artifact,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var now = _timeProvider.GetUtcNow();
        if (_artifacts.Count >= ArtifactSweepThreshold)
        {
            SweepExpiredArtifacts(now);
        }

        if (!_artifacts.ContainsKey(artifact.ArtifactId) && _artifacts.Count >= MaxArtifacts)
        {
            SweepExpiredArtifacts(now);
            if (_artifacts.Count >= MaxArtifacts)
            {
                throw new InvalidOperationException("In-memory analysis content store artifact capacity reached.");
            }
        }

        _artifacts[artifact.ArtifactId] = artifact;
        return Task.FromResult(artifact);
    }

    private void SweepExpiredArtifacts(DateTimeOffset now)
    {
        foreach (var entry in _artifacts)
        {
            if (entry.Value.ExpiresAt is { } expiresAt && expiresAt <= now)
            {
                _artifacts.TryRemove(entry);
            }
        }
    }

    public Task<ResultArtifactRecord?> GetArtifactAsync(
        string artifactId,
        CancellationToken cancellationToken = default)
    {
        if (!_artifacts.TryGetValue(artifactId, out var artifact))
        {
            return Task.FromResult<ResultArtifactRecord?>(null);
        }

        if (artifact.ExpiresAt.HasValue && artifact.ExpiresAt.Value <= _timeProvider.GetUtcNow())
        {
            _artifacts.TryRemove(new KeyValuePair<string, ResultArtifactRecord>(artifactId, artifact));
            return Task.FromResult<ResultArtifactRecord?>(null);
        }

        return Task.FromResult<ResultArtifactRecord?>(artifact);
    }

    public Task<IReadOnlyList<ResultArtifactRecord>> ListArtifactsForJobAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var artifacts = _artifacts.Values
            .Where(artifact => string.Equals(artifact.JobId, jobId, StringComparison.Ordinal)
                && (!artifact.ExpiresAt.HasValue || artifact.ExpiresAt.Value > now))
            .OrderBy(artifact => artifact.CreatedAt)
            .ToArray();
        return Task.FromResult<IReadOnlyList<ResultArtifactRecord>>(artifacts);
    }
}

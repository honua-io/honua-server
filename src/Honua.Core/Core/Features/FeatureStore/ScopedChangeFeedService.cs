// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore;

[RequiresPublishedLayerScope]
public sealed class ScopedChangeFeedService
{
    private readonly IChangeTracker _changeTracker;
    private readonly IScopedChangeFeatureSource _featureSource;
    private readonly ScopedChangeFeedOptions _options;

    public ScopedChangeFeedService(
        IChangeTracker changeTracker,
        IScopedChangeFeatureSource featureSource,
        ScopedChangeFeedOptions? options = null)
    {
        _changeTracker = changeTracker ?? throw new ArgumentNullException(nameof(changeTracker));
        _featureSource = featureSource ?? throw new ArgumentNullException(nameof(featureSource));
        _options = options ?? new ScopedChangeFeedOptions();
        ValidateOptions(_options);
    }

    public async Task<ScopedChangeFeedResponse> PullAsync(
        ScopedChangeFeedRequest request,
        IScopedChangeAccessEvaluator access,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(access);

        var (cursor, pageSize) = ValidateAndParseRequest(request);
        if (!await access.CanReadLayerAsync(request.LayerId, cancellationToken).ConfigureAwait(false))
        {
            return new ScopedChangeFeedResponse { Status = ScopedChangeFeedStatus.AccessDenied, Entries = [] };
        }

        var currentGen = await _changeTracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
        var compactedThrough = await _changeTracker.GetCompactedThroughGenerationAsync(cancellationToken).ConfigureAwait(false);
        var resyncFloor = ComputeResyncFloor(currentGen, compactedThrough);
        if (IsCursorStale(cursor, resyncFloor, currentGen))
        {
            return ResyncRequiredResponse(currentGen, resyncFloor);
        }

        var pageOptions = new PageReadOptions
        {
            LayerId = request.LayerId,
            Cursor = cursor,
            ThroughGen = cursor?.PinnedThroughGeneration ?? currentGen,
            PageSize = pageSize
        };
        return await ReadAndBuildResponseAsync(
            new OkResponseInput
            {
                Request = request,
                Access = access,
                PageOptions = pageOptions,
                CurrentGen = currentGen
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static ScopedChangeFeedResponse ResyncRequiredResponse(long currentGen, long resyncFloor)
        => new()
        {
            Status = ScopedChangeFeedStatus.ResyncRequired,
            Entries = [],
            ThroughGeneration = currentGen,
            ResyncFloorGeneration = resyncFloor
        };

    private sealed class OkResponseInput
    {
        public required ScopedChangeFeedRequest Request { get; init; }
        public required IScopedChangeAccessEvaluator Access { get; init; }
        public required PageReadOptions PageOptions { get; init; }
        public required long CurrentGen { get; init; }
    }

    private sealed class PageReadOptions
    {
        public required int LayerId { get; init; }
        public required ScopedChangeFeedCursor? Cursor { get; init; }
        public required long ThroughGen { get; init; }
        public required int PageSize { get; init; }
    }

    private readonly record struct EntryProjectionOptions(
        ScopedChangeFeedRequest Request,
        IScopedChangeAccessEvaluator Access);

    private async Task<ScopedChangeFeedResponse> ReadAndBuildResponseAsync(
        OkResponseInput input,
        CancellationToken cancellationToken)
    {
        var window = await ReadOrderedPageAsync(input.PageOptions, cancellationToken).ConfigureAwait(false);
        var compactedAfter = await _changeTracker.GetCompactedThroughGenerationAsync(cancellationToken).ConfigureAwait(false);
        var postReadFloor = ComputeResyncFloor(input.CurrentGen, compactedAfter);
        if (IsCursorStale(input.PageOptions.Cursor, postReadFloor, input.CurrentGen))
        {
            return ResyncRequiredResponse(input.CurrentGen, postReadFloor);
        }

        var entries = await ProjectEntriesAsync(
            new EntryProjectionOptions(input.Request, input.Access),
            window.Page,
            cancellationToken).ConfigureAwait(false);
        var throughGen = input.PageOptions.ThroughGen;
        var nextCursor = window.HasMore
            ? new ScopedChangeFeedCursor(window.Page[^1].Generation, window.Page[^1].ObjectId, throughGen)
            : new ScopedChangeFeedCursor(throughGen, long.MaxValue, PinnedThroughGeneration: null);

        return new ScopedChangeFeedResponse
        {
            Status = ScopedChangeFeedStatus.Ok,
            Entries = entries,
            NextCursor = nextCursor.Format(),
            HasMore = window.HasMore,
            ThroughGeneration = throughGen,
            ResyncFloorGeneration = postReadFloor
        };
    }

    private async Task<(List<FeatureChange> Page, bool HasMore)> ReadOrderedPageAsync(
        PageReadOptions options,
        CancellationToken cancellationToken)
    {
        var afterGen = options.Cursor?.AfterGeneration ?? 0;
        var afterObjId = options.Cursor?.AfterObjectId ?? -1;
        var sinceGen = afterGen > 0 && afterObjId < long.MaxValue ? afterGen - 1 : afterGen;

        var raw = await _changeTracker.GetChangesInWindowAsync(
            new FeatureChangeWindow
            {
                SinceGeneration = sinceGen,
                ThroughGeneration = options.ThroughGen,
                LayerIds = [options.LayerId],
                Limit = options.PageSize + 1,
                AfterGeneration = options.Cursor?.AfterGeneration,
                AfterObjectId = options.Cursor?.AfterObjectId
            },
            cancellationToken).ConfigureAwait(false);

        var filtered = raw
            .Where(change => change.Generation <= options.ThroughGen
                && (change.Generation > afterGen
                    || (change.Generation == afterGen && change.ObjectId > afterObjId)))
            .OrderBy(static change => change.Generation)
            .ThenBy(static change => change.ObjectId)
            .Take(options.PageSize + 1)
            .ToList();

        var hasMore = filtered.Count > options.PageSize;
        if (hasMore)
        {
            filtered.RemoveAt(filtered.Count - 1);
        }

        return (filtered, hasMore);
    }

    private async Task<List<ScopedChangeEntry>> ProjectEntriesAsync(
        EntryProjectionOptions options,
        List<FeatureChange> changes,
        CancellationToken cancellationToken)
    {
        var entries = new List<ScopedChangeEntry>(changes.Count);
        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(await ProjectEntryAsync(options, change, cancellationToken).ConfigureAwait(false));
        }

        return entries;
    }

    private async Task<ScopedChangeEntry> ProjectEntryAsync(
        EntryProjectionOptions options,
        FeatureChange change,
        CancellationToken cancellationToken)
    {
        if (change.Operation == FeatureChangeOperation.Delete)
        {
            return ScopedChangeEntry.Tombstone(change.ObjectId, change.Generation, ScopedTombstoneReason.Deleted);
        }

        var loaded = await _featureSource
            .GetCurrentFeatureAsync(options.Request.LayerId, change.ObjectId, cancellationToken)
            .ConfigureAwait(false);
        if (loaded is not { } feature)
        {
            return ScopedChangeEntry.Tombstone(change.ObjectId, change.Generation, ScopedTombstoneReason.Deleted);
        }

        if (!options.Access.CanReadFeature(feature))
        {
            return ScopedChangeEntry.Tombstone(change.ObjectId, change.Generation, ScopedTombstoneReason.PermissionRevoked);
        }

        if (options.Request.AreaScope is { } bounds && !_featureSource.IsWithinBounds(feature, bounds))
        {
            return ScopedChangeEntry.Tombstone(change.ObjectId, change.Generation, ScopedTombstoneReason.LeftAreaScope);
        }

        return ScopedChangeEntry.Upsert(change.Generation, feature);
    }

    private (ScopedChangeFeedCursor? Cursor, int PageSize) ValidateAndParseRequest(ScopedChangeFeedRequest request)
    {
        if (request.LayerId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "LayerId cannot be negative.");
        }

        if (request.AreaScope is { } bounds && !bounds.IsValid())
        {
            throw new ArgumentException("AreaScope bounds must be finite and ordered.", nameof(request));
        }

        ScopedChangeFeedCursor? cursor = null;
        if (!string.IsNullOrEmpty(request.Cursor))
        {
            cursor = ScopedChangeFeedCursor.Parse(request.Cursor)
                ?? throw new ArgumentException("Cursor is malformed.", nameof(request));
        }

        var requestedSize = request.PageSize ?? _options.DefaultPageSize;
        if (requestedSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "PageSize must be positive.");
        }

        var pageSize = Math.Min(requestedSize, _options.MaxPageSize);
        return (cursor, pageSize);
    }

    private long ComputeResyncFloor(long currentGen, long compactedThrough)
    {
        var retentionFloor = currentGen > _options.RetentionGenerations
            ? currentGen - _options.RetentionGenerations
            : 0;
        return Math.Max(compactedThrough, retentionFloor);
    }

    private static bool IsCursorStale(ScopedChangeFeedCursor? cursor, long resyncFloor, long currentGen)
    {
        if (cursor is not { } parsed)
        {
            return resyncFloor > 0;
        }

        return parsed.AfterGeneration < resyncFloor
               || (parsed.PinnedThroughGeneration is { } pinned && pinned > currentGen)
               || parsed.AfterGeneration > currentGen;
    }

    private static void ValidateOptions(ScopedChangeFeedOptions options)
    {
        if (options.RetentionGenerations < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RetentionGenerations cannot be negative.");
        }

        if (options.DefaultPageSize <= 0 || options.MaxPageSize < options.DefaultPageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Page size options must be positive with MaxPageSize >= DefaultPageSize.");
        }
    }
}

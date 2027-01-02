// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcApiFeaturesMigrationScanner
{
    private const int MaxMissingCollectionArtifacts = 25;

    private readonly record struct CollectionListScanRequest
    {
        public required Uri CollectionsUri { get; init; }
        public required Uri ServiceUri { get; init; }
        public required OgcApiFeaturesScanRequest Request { get; init; }
        public required ScanBudget Budget { get; init; }
    }

    private readonly record struct CollectionScanGapSummary
    {
        public int ScannedCount { get; init; }
        public int MaxCollections { get; init; }
        public int TimedOutAt { get; init; }
    }

    private async Task<OgcApiFeaturesCollectionSnapshot[]> ReadCollectionsAsync(
        CollectionListScanRequest input,
        ScanIssueAccumulator issues)
    {
        using var document = await GetJsonDocumentAsync(input.CollectionsUri, input.Budget.ScanToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("collections", out var collectionsElement) ||
            collectionsElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var maxCollections = input.Request.MaxCollections <= 0 ? OgcApiFeaturesScanRequest.DefaultMaxCollections : input.Request.MaxCollections;
        var sharedCrs = ReadStringArray(document.RootElement, "crs");
        var entries = CollectNamedCollections(collectionsElement);
        var scope = new CollectionScanScope
        {
            ServiceUri = input.ServiceUri,
            ScanRequest = input.Request,
            SharedCrs = sharedCrs,
            Budget = input.Budget,
            Issues = issues
        };
        var collections = await ScanCollectionsWithinLimitAsync(entries, maxCollections, scope).ConfigureAwait(false);

        return collections
            .OrderBy(static collection => collection.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static List<(JsonElement Element, string Id)> CollectNamedCollections(JsonElement collectionsElement)
    {
        var entries = new List<(JsonElement Element, string Id)>();
        foreach (var element in collectionsElement.EnumerateArray())
        {
            var id = ReadString(element, "id");
            if (!string.IsNullOrWhiteSpace(id))
            {
                entries.Add((element, id));
            }
        }

        return entries;
    }

    private async Task<List<OgcApiFeaturesCollectionSnapshot>> ScanCollectionsWithinLimitAsync(
        List<(JsonElement Element, string Id)> entries,
        int maxCollections,
        CollectionScanScope scope)
    {
        var collections = new List<OgcApiFeaturesCollectionSnapshot>();
        var scanLimit = Math.Min(entries.Count, maxCollections);
        var timedOutAt = -1;

        for (var index = 0; index < scanLimit; index++)
        {
            scope.Budget.CallerToken.ThrowIfCancellationRequested();
            if (scope.Budget.IsTimedOut)
            {
                timedOutAt = index;
                break;
            }

            try
            {
                var (element, id) = entries[index];
                collections.Add(await ReadCollectionAsync(BuildCollectionRequest(element, id, scope)).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (scope.Budget.IsTimedOut)
            {
                timedOutAt = index;
                break;
            }
        }

        var gaps = new CollectionScanGapSummary
        {
            ScannedCount = collections.Count,
            MaxCollections = maxCollections,
            TimedOutAt = timedOutAt
        };
        RecordCollectionScanGaps(entries, gaps, scope);
        return collections;
    }

    private static void RecordCollectionScanGaps(
        List<(JsonElement Element, string Id)> entries,
        CollectionScanGapSummary gaps,
        CollectionScanScope scope)
    {
        if (gaps.TimedOutAt >= 0)
        {
            if (gaps.ScannedCount == 0)
            {
                throw new OperationCanceledException("OGC API Features scan timed out.", scope.Budget.TimeoutToken);
            }

            scope.Issues.LeftOutCollections = true;
            var remainingCount = entries.Count - gaps.ScannedCount;
            scope.Issues.AddTimeout(
                "collections:timed-out",
                $"OGC API Features scan timed out after scanning {gaps.ScannedCount} of {entries.Count} collection(s); {remainingCount} remaining collection(s) were not scanned.");
            foreach (var (_, id) in entries.Skip(gaps.TimedOutAt).Take(MaxMissingCollectionArtifacts))
            {
                scope.Issues.MissingArtifacts.Add($"collection:{id}");
            }

            return;
        }

        if (entries.Count > gaps.MaxCollections)
        {
            scope.Issues.LeftOutCollections = true;
            var omittedCount = entries.Count - gaps.MaxCollections;
            scope.Issues.Warnings.Add(
                $"OGC API Features scan reached the collection limit ({gaps.MaxCollections}); {omittedCount} of {entries.Count} collection(s) were not scanned.");
            scope.Issues.MissingArtifacts.Add($"collections:truncated:{omittedCount}");
        }
    }

    private readonly record struct ScanBudget
    {
        public CancellationToken ScanToken { get; init; }
        public CancellationToken TimeoutToken { get; init; }
        public CancellationToken CallerToken { get; init; }

        public bool IsTimedOut => TimeoutToken.IsCancellationRequested && !CallerToken.IsCancellationRequested;
    }

    private sealed class ScanIssueAccumulator
    {
        public List<string> Warnings { get; } = [];
        public List<string> MissingArtifacts { get; } = [];
        public bool LeftOutCollections { get; set; }

        public void AddTimeout(string missingArtifact, string warning)
        {
            Warnings.Add(warning);
            MissingArtifacts.Add(missingArtifact);
        }
    }

    private readonly record struct CollectionScanScope
    {
        public required Uri ServiceUri { get; init; }
        public required OgcApiFeaturesScanRequest ScanRequest { get; init; }
        public required IReadOnlyList<string> SharedCrs { get; init; }
        public required ScanBudget Budget { get; init; }
        public required ScanIssueAccumulator Issues { get; init; }
    }

    private static CollectionReadRequest BuildCollectionRequest(
        JsonElement element,
        string id,
        CollectionScanScope scope) => new()
        {
            Element = element,
            Id = id,
            ServiceUri = scope.ServiceUri,
            ScanRequest = scope.ScanRequest,
            SharedCrs = scope.SharedCrs,
            Budget = scope.Budget,
            Issues = scope.Issues
        };

    private readonly record struct CollectionReadRequest
    {
        public required JsonElement Element { get; init; }
        public required string Id { get; init; }
        public required Uri ServiceUri { get; init; }
        public required OgcApiFeaturesScanRequest ScanRequest { get; init; }
        public required IReadOnlyList<string> SharedCrs { get; init; }
        public required ScanBudget Budget { get; init; }
        public required ScanIssueAccumulator Issues { get; init; }
    }
}

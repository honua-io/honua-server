// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Migration.Domain;
using Microsoft.Extensions.Logging;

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

    private readonly record struct PageTimeoutInfo(int TimedOutAt, Uri? NextPageUri);

    private sealed class CollectionPagingState(
        CollectionListScanRequest input,
        ScanIssueAccumulator issues,
        int maxCollections)
    {
        public CollectionListScanRequest Input { get; } = input;
        public ScanIssueAccumulator Issues { get; } = issues;
        public int MaxCollections { get; } = maxCollections;
        public int MaxPages { get; } = Math.Max(maxCollections, 100) + 1;
        public List<OgcApiFeaturesCollectionSnapshot> Collections { get; } = [];
        public HashSet<string> VisitedPageKeys { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SeenCollectionIds { get; } = new(StringComparer.Ordinal);
        public int PagesFetched { get; set; }
        public int DiscoveredCount { get; set; }
    }

    private async Task<OgcApiFeaturesCollectionSnapshot[]> ReadCollectionsAsync(
        CollectionListScanRequest input,
        ScanIssueAccumulator issues)
    {
        var maxCollections = input.Request.MaxCollections <= 0 ? OgcApiFeaturesScanRequest.DefaultMaxCollections : input.Request.MaxCollections;
        var state = new CollectionPagingState(input, issues, maxCollections);
        var nextUri = input.CollectionsUri;

        while (nextUri is not null)
        {
            input.Budget.CallerToken.ThrowIfCancellationRequested();
            if (!TryStartPage(nextUri, state))
            {
                break;
            }

            using var document = await TryFetchCollectionsPageAsync(nextUri, state).ConfigureAwait(false);
            if (document is null)
            {
                break;
            }

            nextUri = await ProcessCollectionsPageAsync(document.RootElement, nextUri, state).ConfigureAwait(false);
        }

        return state.Collections
            .OrderBy(static collection => collection.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool TryStartPage(Uri pageUri, CollectionPagingState state)
    {
        if (state.PagesFetched > 0 && state.Input.Budget.IsTimedOut)
        {
            RecordAdditionalPagesTimeout(state);
            return false;
        }

        if (!state.VisitedPageKeys.Add(NormalizePageKey(pageUri)))
        {
            RecordPagingCycle(state);
            return false;
        }

        if (state.PagesFetched >= state.MaxPages)
        {
            state.Issues.AddLeftOutCollections(
                "collections:truncated:more-pages",
                $"OGC API Features scan reached the collections page limit ({state.MaxPages}); additional collections pages were not scanned.");
            return false;
        }

        state.PagesFetched++;
        return true;
    }

    private async Task<JsonDocument?> TryFetchCollectionsPageAsync(Uri pageUri, CollectionPagingState state)
    {
        if (state.PagesFetched == 1)
        {
            return await GetJsonDocumentAsync(pageUri, state.Input.Budget.ScanToken).ConfigureAwait(false);
        }

        try
        {
            return await GetJsonDocumentAsync(pageUri, state.Input.Budget.ScanToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (state.Input.Budget.IsTimedOut)
        {
            if (state.Collections.Count == 0)
            {
                throw;
            }

            RecordAdditionalPagesTimeout(state);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException ||
                                   ex is OperationCanceledException && !state.Input.Budget.ScanToken.IsCancellationRequested)
        {
            if (state.Collections.Count == 0)
            {
                throw;
            }

            RecordPagingError(pageUri, state, ex);
            return null;
        }
    }

    private async Task<Uri?> ProcessCollectionsPageAsync(
        JsonElement root,
        Uri currentPageUri,
        CollectionPagingState state)
    {
        if (!root.TryGetProperty("collections", out var collectionsElement) ||
            collectionsElement.ValueKind != JsonValueKind.Array)
        {
            if (state.PagesFetched > 1)
            {
                state.Issues.AddLeftOutCollections(
                    "collections:paging-error",
                    $"OGC API Features collections paging stopped after scanning {state.Collections.Count} collection(s) because a subsequent page did not include a collections array.");
            }

            return null;
        }

        var scope = new CollectionScanScope
        {
            ServiceUri = state.Input.ServiceUri,
            ScanRequest = state.Input.Request,
            SharedCrs = ReadStringArray(root, "crs"),
            Budget = state.Input.Budget,
            Issues = state.Issues
        };
        var entries = CollectNewNamedCollections(collectionsElement, state.SeenCollectionIds);
        state.DiscoveredCount += entries.Count;
        var nextPageUri = FindNextCollectionsPageUri(root, currentPageUri);
        var omittedOnPage = Math.Max(0, entries.Count - (state.MaxCollections - state.Collections.Count));
        var timedOutAt = await ScanPageEntriesAsync(entries, scope, state).ConfigureAwait(false);

        if (timedOutAt >= 0)
        {
            RecordPageTimeout(entries, new PageTimeoutInfo(timedOutAt, nextPageUri), state);
            return null;
        }

        return ResolveNextCollectionsPage(omittedOnPage, nextPageUri, state);
    }

    private static List<(JsonElement Element, string Id)> CollectNewNamedCollections(
        JsonElement collectionsElement,
        HashSet<string> seenIds)
    {
        var entries = new List<(JsonElement Element, string Id)>();
        foreach (var element in collectionsElement.EnumerateArray())
        {
            var id = ReadString(element, "id");
            if (!string.IsNullOrWhiteSpace(id) && seenIds.Add(id))
            {
                entries.Add((element, id));
            }
        }

        return entries;
    }

    private async Task<int> ScanPageEntriesAsync(
        List<(JsonElement Element, string Id)> entries,
        CollectionScanScope scope,
        CollectionPagingState state)
    {
        var scanLimit = Math.Min(entries.Count, state.MaxCollections - state.Collections.Count);
        for (var index = 0; index < scanLimit; index++)
        {
            scope.Budget.CallerToken.ThrowIfCancellationRequested();
            if (scope.Budget.IsTimedOut)
            {
                return index;
            }

            try
            {
                var (element, id) = entries[index];
                state.Collections.Add(await ReadCollectionAsync(BuildCollectionRequest(element, id, scope)).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (scope.Budget.IsTimedOut)
            {
                return index;
            }
        }

        return -1;
    }

    private static void RecordPageTimeout(
        List<(JsonElement Element, string Id)> entries,
        PageTimeoutInfo timeout,
        CollectionPagingState state)
    {
        if (state.Collections.Count == 0)
        {
            throw new OperationCanceledException("OGC API Features scan timed out.", state.Input.Budget.TimeoutToken);
        }

        var remainingCount = state.DiscoveredCount - state.Collections.Count;
        var warning = timeout.NextPageUri is null
            ? $"OGC API Features scan timed out after scanning {state.Collections.Count} of {state.DiscoveredCount} collection(s); {remainingCount} remaining collection(s) were not scanned."
            : $"OGC API Features scan timed out after scanning {state.Collections.Count} collection(s); at least {remainingCount} remaining collection(s) and additional pages were not scanned.";
        state.Issues.AddLeftOutCollections("collections:timed-out", warning);
        foreach (var (_, id) in entries.Skip(timeout.TimedOutAt).Take(MaxMissingCollectionArtifacts))
        {
            state.Issues.MissingArtifacts.Add($"collection:{id}");
        }
    }

    private static Uri? ResolveNextCollectionsPage(
        int omittedOnPage,
        Uri? nextPageUri,
        CollectionPagingState state)
    {
        if (omittedOnPage > 0)
        {
            RecordCollectionLimitTruncation(omittedOnPage, nextPageUri, state);
            return null;
        }

        if (state.Collections.Count < state.MaxCollections || nextPageUri is null)
        {
            return state.Collections.Count < state.MaxCollections ? nextPageUri : null;
        }

        if (state.VisitedPageKeys.Contains(NormalizePageKey(nextPageUri)))
        {
            RecordPagingCycle(state);
            return null;
        }

        state.Issues.AddLeftOutCollections(
            "collections:truncated:more-pages",
            $"OGC API Features scan reached the collection limit ({state.MaxCollections}); additional collections pages were not scanned.");
        return null;
    }

    private static void RecordCollectionLimitTruncation(
        int omittedOnPage,
        Uri? nextPageUri,
        CollectionPagingState state)
    {
        if (nextPageUri is null)
        {
            state.Issues.AddLeftOutCollections(
                $"collections:truncated:{omittedOnPage}",
                $"OGC API Features scan reached the collection limit ({state.MaxCollections}); {omittedOnPage} of {state.DiscoveredCount} collection(s) were not scanned.");
            return;
        }

        state.Issues.AddLeftOutCollections(
            $"collections:truncated:{omittedOnPage}+",
            $"OGC API Features scan reached the collection limit ({state.MaxCollections}); at least {omittedOnPage} collection(s) on this page and additional pages were not scanned.");
    }

    private static void RecordAdditionalPagesTimeout(CollectionPagingState state)
        => state.Issues.AddLeftOutCollections(
            "collections:timed-out",
            $"OGC API Features scan timed out after scanning {state.Collections.Count} collection(s); additional collections pages were not scanned.");

    private static void RecordPagingCycle(CollectionPagingState state)
    {
        state.Issues.AddLeftOutCollections(
            "collections:paging-cycle",
            "OGC API Features collections paging encountered a cycle; remaining collections may not have been scanned.");
    }

    private void RecordPagingError(Uri pageUri, CollectionPagingState state, Exception ex)
    {
        state.Issues.AddLeftOutCollections(
            "collections:paging-error",
            $"OGC API Features collections paging stopped after scanning {state.Collections.Count} collection(s) because a subsequent page could not be read.");
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var pageUrl = MigrationSourceUrls.ToSafeSourceUrl(pageUri);
            Log.OptionalDocumentUnavailable(_logger, "collections-page", pageUrl, ex);
        }
    }

    private static Uri? FindNextCollectionsPageUri(JsonElement root, Uri currentPageUri)
        => OrderByMediaTypePreference(ReadLinks(root).Where(static link => IsRel(link, "next")), "application/json")
            .Select(link => ResolvePageRelativeUri(link.Href, currentPageUri))
            .FirstOrDefault(static uri => uri is not null);

    private static Uri? ResolvePageRelativeUri(string href, Uri currentPageUri)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return null;
        }

        return !MigrationSourceUrls.IsSourceRelativeHref(href) && Uri.TryCreate(href, UriKind.Absolute, out var absolute)
            ? absolute
            : Uri.TryCreate(currentPageUri, href, out var relative)
                ? relative
                : null;
    }

    private static int GetJsonLinkPreference(string? mediaType, string? preferredMediaType = null)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return 2;
        }

        var bare = mediaType.Split(';', 2)[0].Trim();
        if (preferredMediaType is not null && bare.Equals(preferredMediaType, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return bare.Contains("json", StringComparison.OrdinalIgnoreCase) ? 1 : 3;
    }

    private static string NormalizePageKey(Uri uri)
        => uri.GetLeftPart(UriPartial.Query);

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
        public bool LeftOutCollections { get; private set; }

        public void AddLeftOutCollections(string missingArtifact, string warning)
        {
            LeftOutCollections = true;
            AddTimeout(missingArtifact, warning);
        }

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

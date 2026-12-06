// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;

namespace Honua.Core.Features.Studio.Services;

public sealed class StoreStudioSourceReferenceIndex : IStudioSourceReferenceIndex
{
    private const int PageSize = 200;

    private readonly IStudioPackageStore _store;

    public StoreStudioSourceReferenceIndex(IStudioPackageStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<IReadOnlyList<StudioSourceReferenceRow>> FindReferencingItemsAsync(
        StudioSourceReferenceQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.IsEmpty)
        {
            return [];
        }

        var found = new Dictionary<Guid, StudioSourceReferenceRow>();
        await CollectSavedItemsAsync(query, found, cancellationToken).ConfigureAwait(false);
        await CollectDraftsAsync(query, found, cancellationToken).ConfigureAwait(false);
        return found.Values.OrderBy(row => row.PackageKey, StringComparer.Ordinal).ToArray();
    }

    private async Task CollectSavedItemsAsync(
        StudioSourceReferenceQuery query,
        Dictionary<Guid, StudioSourceReferenceRow> found,
        CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            var page = await _store.ListContentItemsAsync(
                new StudioContentItemQuery { Cursor = cursor, Limit = PageSize }, cancellationToken).ConfigureAwait(false);
            foreach (var item in page.Items.Where(item => !found.ContainsKey(item.ItemId)))
            {
                if (await AnySavedVersionReferencesAsync(item, query, cancellationToken).ConfigureAwait(false))
                {
                    found[item.ItemId] = Row(item.ItemId, item.Family, item.PackageKey);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    private async Task<bool> AnySavedVersionReferencesAsync(
        StudioContentItemSummary item,
        StudioSourceReferenceQuery query,
        CancellationToken cancellationToken)
    {
        foreach (var versionId in new[] { item.CurrentVersionId, item.PublishedVersionId }.OfType<Guid>().Distinct())
        {
            var version = await _store.GetVersionAsync(item.ItemId, versionId, cancellationToken).ConfigureAwait(false);
            if (version is not null && EnvelopeReferences(version.Envelope, query))
            {
                return true;
            }
        }

        return false;
    }

    private async Task CollectDraftsAsync(
        StudioSourceReferenceQuery query,
        Dictionary<Guid, StudioSourceReferenceRow> found,
        CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            var page = await _store.ListDraftsAsync(
                new StudioPackageDraftQuery { Cursor = cursor, Limit = PageSize }, cancellationToken).ConfigureAwait(false);
            foreach (var draft in page.Items.Where(draft => !found.ContainsKey(draft.ItemId)
                && EnvelopeReferences(draft.Envelope, query)))
            {
                found[draft.ItemId] = Row(draft.ItemId, draft.Family, draft.PackageKey);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    private static bool EnvelopeReferences(StudioPackageEnvelope envelope, StudioSourceReferenceQuery query)
        => StudioSourceReferenceMatcher.References(
            JsonSerializer.SerializeToElement(envelope, StudioJsonContext.Default.StudioPackageEnvelope), query);

    private static StudioSourceReferenceRow Row(Guid itemId, StudioPackageFamily family, string packageKey) => new()
    {
        ItemId = itemId.ToString("D"),
        Family = family.ToString().ToLowerInvariant(),
        PackageKey = packageKey
    };
}

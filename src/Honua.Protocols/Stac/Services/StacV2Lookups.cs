// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Stac.Services;

internal static class StacV2Lookups
{
    internal readonly record struct ResolvedStacPublication(
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        MetadataV2Service Service,
        int LayerIndex,
        MetadataV2GraphSnapshot Snapshot)
    {
        public int? StorageLayerId => Snapshot.ResolveStorageLayerId(Publication, Resource);

        // Unique for each dataset, unlike the per-service LayerIndex.
        public int CollectionNumber => StorageLayerId ?? LayerIndex;

        public string CollectionId => AdvertisedCollectionId(Snapshot, Publication, Resource);
    }

    // A collection is advertised by the number of its dataset while that number leads back to it, and otherwise by its own id.
    internal static string AdvertisedCollectionId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object resource)
    {
        if (snapshot.ResolveStorageLayerId(publication, resource) is not { } storageLayerId)
        {
            return (publication.LayerIndex ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return SharedLayerName.ForStorageNumber(snapshot, storageLayerId).Means(publication)
            ? storageLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : publication.Metadata.Id;
    }

    // The entry of the layer that a dataset number means, among the entries with that number that the caller may read.
    private static ResolvedStacPublication SelectNumberedCollection(
        MetadataV2GraphSnapshot snapshot,
        ResolvedStacPublication[] readable,
        int storageLayerId)
    {
        var numbered = LayerValidationHelpers.SelectTripleForLayerId(
            snapshot, [.. readable.Select(static item => item.Publication)], storageLayerId, StacProtocolConstants.ProtocolName).Publication;
        return readable.First(item => ReferenceEquals(item.Publication, numbered));
    }

    public static async Task<ResolvedStacPublication[]> ResolveVisibleStacPublicationsAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var snapshot = await GetSnapshotAsync(context, cancellationToken).ConfigureAwait(false);

        var resolved = new List<ResolvedStacPublication>();
        foreach (var pub in snapshot.Graph.Publications)
        {
            if (!pub.LayerIndex.HasValue)
            {
                continue;
            }
            if (!IsStacCollectionPublication(pub))
            {
                continue;
            }
            if (!snapshot.Index.ServicesById.TryGetValue(pub.ServiceId, out var service) ||
                !StacProtocolConstants.IsEnabled(service, pub))
            {
                continue;
            }

            var resource = snapshot.ResolveResource(pub);
            if (resource is null)
            {
                continue;
            }
            if (!snapshot.IsRoutable(pub))
            {
                continue;
            }

            if (!TenantScopeHelpers.IsPublicationVisible(context, pub, resource, service))
            {
                continue;
            }

            if (!await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context, resource, service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false)
                || await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context, resource, cancellationToken).ConfigureAwait(false) is not { } callerResource)
            {
                continue;
            }

            resolved.Add(new ResolvedStacPublication(pub, callerResource, service, pub.LayerIndex.Value, snapshot));
        }

        // Deterministic order keyed on layer index keeps catalog child links stable.
        resolved.Sort(static (a, b) => a.LayerIndex.CompareTo(b.LayerIndex));
        return resolved.ToArray();
    }

    internal readonly record struct StacPublicationResolution(
        ResolvedStacPublication? Publication,
        string? AmbiguityError);

    public static async Task<ResolvedStacPublication?> ResolveStacPublicationAsync(
        HttpContext context,
        string collectionId,
        CancellationToken cancellationToken)
    {
        var result = await ResolveStacPublicationResultAsync(context, collectionId, cancellationToken)
            .ConfigureAwait(false);
        return result.AmbiguityError is null ? result.Publication : null;
    }

    public static async Task<StacPublicationResolution> ResolveStacPublicationResultAsync(
        HttpContext context,
        string collectionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(collectionId))
        {
            return default;
        }

        var snapshot = await GetSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        int? numericId = int.TryParse(
            collectionId.Trim(),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var parsed)
                ? parsed
                : null;

        var visible = CollectVisibleStacPublications(context, snapshot);
        var lookup = new CollectionLookup(context, visible, collectionId);
        if (numericId is not { } number)
        {
            return await ResolveByNameAsync(lookup, cancellationToken).ConfigureAwait(false);
        }

        var numbered = visible.FindAll(item => item.StorageLayerId == number).ToArray();
        return numbered.Length > 0
            ? await ResolveByStorageNumberAsync(context, numbered, cancellationToken).ConfigureAwait(false)
            : await ResolveByLayerIndexAsync(lookup, number, cancellationToken).ConfigureAwait(false);
    }

    private sealed record CollectionLookup(HttpContext Context, List<ResolvedStacPublication> Visible, string CollectionId);

    private static async Task<StacPublicationResolution> ResolveByStorageNumberAsync(
        HttpContext context, ResolvedStacPublication[] numbered, CancellationToken cancellationToken)
    {
        var storageLayerId = numbered[0].StorageLayerId;
        var snapshot = numbered[0].Snapshot;
        var number = SharedLayerName.ForStorageNumber(snapshot, storageLayerId);
        var meant = AmongMeant(number, numbered);
        if (meant.Length == 0)
        {
            return default;
        }

        var readable = await FilterReadableStacMatchesAsync(context, meant, cancellationToken).ConfigureAwait(false);
        number.EnsureDecidedFor(readable.Select(static item => item.Publication));
        return new StacPublicationResolution(
            readable.Length > 0 ? SelectNumberedCollection(snapshot, readable, storageLayerId) : meant[0], null);
    }

    private static async Task<StacPublicationResolution> ResolveByNameAsync(
        CollectionLookup lookup, CancellationToken cancellationToken)
    {
        var (context, visible, collectionId) = lookup;
        var matches = visible.FindAll(item => MatchesCollectionId(item.Publication, collectionId, null)).ToArray();
        if (matches.Length == 0)
        {
            return default;
        }

        var snapshot = matches[0].Snapshot;
        var named = MeantByName(snapshot, matches, collectionId);
        if (named.Length > 0)
        {
            return new StacPublicationResolution(named[0], null);
        }

        EnsureNameLeadsToOneOf(
            snapshot, await FilterReadableStacMatchesAsync(context, matches, cancellationToken).ConfigureAwait(false), collectionId);
        return default;
    }

    private static async Task<StacPublicationResolution> ResolveByLayerIndexAsync(
        CollectionLookup lookup,
        int layerIndex,
        CancellationToken cancellationToken)
    {
        var (context, visible, collectionId) = lookup;
        var matches = visible.FindAll(item => MatchesCollectionId(item.Publication, collectionId, layerIndex)).ToArray();
        if (matches.Length == 0)
        {
            return default;
        }

        var index = LayerIndexName(matches[0].Snapshot, layerIndex);
        matches = AmongMeant(index, matches);
        if (index.IsUndecidedFor(matches.Select(static item => item.Publication)))
        {
            matches = await FilterReadableStacMatchesAsync(context, matches, cancellationToken).ConfigureAwait(false);
            index.EnsureDecidedFor(matches.Select(static item => item.Publication));
        }

        // Only collections the caller may read decide whether a layer index is ambiguous.
        var readableMatches = matches.Select(static m => m.Resource.Metadata.Id).Distinct(StringComparer.Ordinal).Skip(1).Any()
            ? await FilterReadableStacMatchesAsync(context, matches, cancellationToken).ConfigureAwait(false)
            : matches;
        return SelectNumericStacResolution(readableMatches, collectionId);
    }

    private static ResolvedStacPublication[] AmongMeant(SharedLayerName name, ResolvedStacPublication[] matches)
    {
        var meant = name.MeantAmong(matches.Select(static item => item.Publication)).ToHashSet();
        return Array.FindAll(matches, item => meant.Contains(item.Publication));
    }

    internal static SharedLayerName LayerIndexName(MetadataV2GraphSnapshot snapshot, int layerIndex)
        => SharedLayerName.SharedBy(snapshot, snapshot.Graph.Publications.Where(layer => MatchesCollectionId(
            layer, layerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), layerIndex)));

    private static async Task<ResolvedStacPublication[]> FilterReadableStacMatchesAsync(
        HttpContext context,
        ResolvedStacPublication[] matches,
        CancellationToken cancellationToken)
    {
        var readable = new List<ResolvedStacPublication>(matches.Length);
        foreach (var match in matches)
        {
            if (await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context, match.Resource, match.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false)
                && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context, match.Resource, cancellationToken).ConfigureAwait(false) is not null)
            {
                readable.Add(match);
            }
        }

        return [.. readable];
    }

    internal static ResolvedStacPublication[] MeantByName(
        MetadataV2GraphSnapshot snapshot, ResolvedStacPublication[] matches, string collectionId)
        => Array.FindAll(matches, item => LayerValidationHelpers.NameLeadsTo(snapshot, item.Publication, collectionId));

    internal static void EnsureNameLeadsToOneOf(
        MetadataV2GraphSnapshot snapshot, ResolvedStacPublication[] readable, string collectionId)
    {
        if (readable.Length > 0 && MeantByName(snapshot, readable, collectionId).Length == 0)
        {
            LayerValidationHelpers.EnsureNameLeadsTo(snapshot, readable[0].Publication, collectionId);
        }
    }

    private static StacPublicationResolution SelectNumericStacResolution(
        ResolvedStacPublication[] matches,
        string collectionId)
    {
        if (matches.Length == 0)
        {
            return default;
        }

        if (matches.Select(static m => m.Resource.Metadata.Id).Distinct(StringComparer.Ordinal).Skip(1).Any())
        {
            var serviceNames = matches
                .Select(static m => $"'{m.Service.Metadata.Name}'")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase);
            return new StacPublicationResolution(
                null,
                $"STAC collection '{collectionId}' is ambiguous across multiple services ({string.Join(", ", serviceNames)}). Use the storage layer id or collection name.");
        }

        return new StacPublicationResolution(matches[0], null);
    }

    private static List<ResolvedStacPublication> CollectVisibleStacPublications(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot)
    {
        var results = new List<ResolvedStacPublication>();
        foreach (var pub in snapshot.Graph.Publications)
        {
            if (!pub.LayerIndex.HasValue || !IsStacCollectionPublication(pub))
            {
                continue;
            }

            if (!snapshot.Index.ServicesById.TryGetValue(pub.ServiceId, out var service) ||
                !StacProtocolConstants.IsEnabled(service, pub))
            {
                continue;
            }

            var resource = snapshot.ResolveResource(pub);
            if (resource is null || !snapshot.IsRoutable(pub) ||
                !TenantScopeHelpers.IsPublicationVisible(context, pub, resource, service))
            {
                continue;
            }

            results.Add(new ResolvedStacPublication(pub, resource, service, pub.LayerIndex.Value, snapshot));
        }

        return results;
    }

    internal static bool MatchesCollectionId(MetadataV2Layer publication, string collectionId, int? numericId)
    {
        if (string.Equals(publication.ServiceLocalId, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Path, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Metadata.Name, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Metadata.Id, collectionId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return numericId.HasValue && publication.LayerIndex == numericId.Value;
    }

    private static bool IsStacCollectionPublication(MetadataV2Layer publication)
        => publication.PublicationType == MetadataV2LayerType.StacCollection;

    private static async Task<MetadataV2GraphSnapshot> GetSnapshotAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var provider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        return await provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }
}

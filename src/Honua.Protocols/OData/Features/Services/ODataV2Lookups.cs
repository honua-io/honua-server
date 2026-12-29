// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OData.Services;

internal static class ODataV2Lookups
{
    internal readonly record struct ResolvedODataPublication(
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        MetadataV2Service Service,
        int LayerIndex,
        int StorageLayerId);

    public static async Task<ResolvedODataPublication[]> ResolveVisibleODataPublicationsAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var publications = await ResolveAllODataPublicationsAsync(context, cancellationToken).ConfigureAwait(false);
        var visible = new List<ResolvedODataPublication>(publications.Length);
        foreach (var publication in publications)
        {
            if (!publication.Publication.IsAdvertised())
            {
                continue;
            }

            if (await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context,
                    publication.Resource,
                    publication.Service,
                    AuthorizationOperation.Query,
                    cancellationToken).ConfigureAwait(false)
                && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context,
                    publication.Resource,
                    cancellationToken).ConfigureAwait(false) is { } callerResource)
            {
                visible.Add(publication with { Resource = callerResource });
            }
        }

        return visible.ToArray();
    }

    public static async Task<ResolvedODataPublication[]> ResolveAllODataPublicationsAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var snapshot = await GetSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        var resolved = new List<ResolvedODataPublication>();
        // The list names a layer by its storage number, so a layer that the number does not lead to is not listed.
        var publications = TenantScopeHelpers.FilterVisiblePublications(context, snapshot, snapshot.Graph.Publications)
            .Where(layer => snapshot.ResolveStorageLayerId(layer) is not { } storageLayerId
                || SharedLayerName.ForStorageNumber(snapshot, storageLayerId).Means(layer))
            .ToArray();
        var primaryServices = LayerValidationHelpers.BuildPrimaryServiceMapByResourceV2(snapshot, ODataProtocolConstants.ProtocolName, publications);
        var selectedPublicationIds = SelectODataPublicationIds(snapshot, primaryServices, publications);

        foreach (var pub in publications)
        {
            if (!selectedPublicationIds.Contains(pub.Metadata.Id))
            {
                continue;
            }
            if (!pub.LayerIndex.HasValue)
            {
                continue;
            }
            if (!snapshot.Index.ServicesById.TryGetValue(pub.ServiceId, out var service))
            {
                continue;
            }
            if (!IsPrimaryPublicationForLayer(pub, service, primaryServices))
            {
                continue;
            }
            if (!ODataProtocolConstants.IsEnabled(service, pub))
            {
                continue;
            }

            var resource = snapshot.ResolveResource(pub);
            if (!snapshot.IsRoutable(pub))
            {
                continue;
            }

            var storageLayerId = ResolveStorageLayerId(snapshot, pub, resource!);
            if (!storageLayerId.HasValue)
            {
                continue;
            }

            resolved.Add(new ResolvedODataPublication(pub, resource!, service, pub.LayerIndex.Value, storageLayerId.Value));
        }

        resolved.Sort(static (a, b) =>
        {
            var indexCompare = a.LayerIndex.CompareTo(b.LayerIndex);
            return indexCompare != 0 ? indexCompare : a.StorageLayerId.CompareTo(b.StorageLayerId);
        });
        return resolved.ToArray();
    }

    internal static int? ResolveStorageLayerId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer? publication,
        MetadataV2Object resource)
        => publication is null
            ? snapshot.ResolveStorageLayerId(resource)
            : snapshot.ResolveStorageLayerId(publication, resource);

    private static bool IsPrimaryPublicationForLayer(
        MetadataV2Layer publication,
        MetadataV2Service service,
        IReadOnlyDictionary<string, MetadataV2Service> primaryServices)
    {
        return !string.IsNullOrWhiteSpace(publication.ObjectId) &&
            primaryServices.TryGetValue(publication.ObjectId, out var primaryService) &&
            string.Equals(primaryService.Metadata.Id, service.Metadata.Id, StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> SelectODataPublicationIds(
        MetadataV2GraphSnapshot snapshot,
        IReadOnlyDictionary<string, MetadataV2Service> primaryServices,
        IEnumerable<MetadataV2Layer> publications)
    {
        return publications
            .Where(publication => publication.LayerIndex.HasValue)
            .Where(publication => snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) &&
                IsPrimaryPublicationForLayer(publication, service, primaryServices) &&
                ODataProtocolConstants.IsEnabled(service, publication) &&
                snapshot.IsRoutable(publication))
            .GroupBy(publication => (publication.ServiceId, LayerIndex: publication.LayerIndex!.Value))
            .Select(group => group.FirstOrDefault(publication =>
                    ServiceProtocols.IsPreferredPublicationType(
                        ServiceProtocols.OData,
                        publication.PublicationType)) ??
                group.First())
            .Select(publication => publication.Metadata.Id)
            .ToHashSet(StringComparer.Ordinal);
    }

    public static async Task<MetadataV2GraphSnapshot> GetSnapshotAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var provider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        return await provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }
}

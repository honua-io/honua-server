// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling;
using Honua.Core.Features.Styling.Abstractions;

namespace Honua.Server.Features.Styling;

internal sealed partial class OgcStyleProjection
{
    private const int MaxImpactAssociations = 200;
    private const int MaxImpactConsumers = 100;

    private static OgcStylesheet? Stamp(OgcStylesheet? sheet, int storedVersion, string canonicalMapLibreJson) =>
        sheet is null ? null : sheet with { StoredVersion = storedVersion, CanonicalMapLibreJson = canonicalMapLibreJson };

    public async Task<SharedStyleImpact?> GetSharedStyleImpactAsync(
        string styleId,
        ISharedStyleConsumerIndex? consumers,
        CancellationToken cancellationToken = default)
    {
        var sheet = await GetPublishedStylesheetAsync(styleId, OgcStyleEncoding.MapboxStyle, cancellationToken)
            .ConfigureAwait(false);
        if (sheet?.CanonicalMapLibreJson is not { Length: > 0 } canonical)
        {
            return null;
        }

        var listed = await ListVisibleAssociationsAsync(styleId, cancellationToken).ConfigureAwait(false);
        var associationsComplete = listed.Count <= MaxImpactAssociations;
        var associations = associationsComplete ? listed : listed.Take(MaxImpactAssociations).ToArray();
        var consumerScan = consumers is null
            ? new SharedStyleConsumerScan { Consumers = [], Complete = false }
            : await consumers.ListConsumersAsync(styleId, MaxImpactConsumers, cancellationToken).ConfigureAwait(false);
        var contentHash = SharedStyleIdentity.ContentHash(canonical);
        var impact = new SharedStyleImpact
        {
            StyleId = styleId,
            StoredVersion = sheet.StoredVersion,
            ReportedVersion = SharedStyleIdentity.ReportedVersion(sheet.StoredVersion),
            EntityTag = SharedStyleIdentity.EntityTag(sheet.StoredVersion, contentHash),
            ContentHash = contentHash,
            ImpactHash = string.Empty,
            ImpactComplete = associationsComplete && consumerScan.Complete,
            Associations = associations,
            Consumers = consumerScan.Consumers
        };
        return impact with { ImpactHash = SharedStyleIdentity.ImpactHash(impact) };
    }

    private async Task<IReadOnlyList<SharedStyleAssociation>> ListVisibleAssociationsAsync(
        string styleId,
        CancellationToken cancellationToken)
    {
        var found = new AssociationList(await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false));
        if (_independentStyleCatalog is not null)
        {
            foreach (var link in await _independentStyleCatalog.ListAssociationsAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(link.StyleId, styleId, StringComparison.Ordinal))
                {
                    found.Add(link.LayerId);
                }
            }
        }

        foreach (var resource in found.Snapshot.Graph.Resources)
        {
            if (!string.Equals(resource.Metadata.Name, styleId, StringComparison.Ordinal))
            {
                continue;
            }

            var storageLayerId = found.Snapshot.ResolveStorageLayerId(resource);
            if (storageLayerId.HasValue)
            {
                found.Add(storageLayerId.Value);
            }
        }

        return found.Associations;
    }

    private sealed class AssociationList
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        public AssociationList(MetadataV2GraphSnapshot snapshot) => Snapshot = snapshot;

        public MetadataV2GraphSnapshot Snapshot { get; }

        public List<SharedStyleAssociation> Associations { get; } = [];

        public void Add(int layerId)
        {
            if (!Snapshot.Index.ResourcesByStorageLayerId.TryGetValue(layerId, out var resource))
            {
                var fallback = layerId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (_seen.Add(fallback))
                {
                    Associations.Add(new SharedStyleAssociation
                    {
                        ResourceId = fallback,
                        Name = "layer " + fallback
                    });
                }

                return;
            }

            var resourceId = string.IsNullOrEmpty(resource.Metadata.Id) ? resource.Metadata.Name : resource.Metadata.Id;
            if (!_seen.Add(resourceId))
            {
                return;
            }

            string? serviceId = null;
            if (Snapshot.Index.ServiceNamesByResource.TryGetValue(resource.Metadata.Id, out var names) && names.Length > 0)
            {
                serviceId = names[0];
            }

            Associations.Add(new SharedStyleAssociation
            {
                ResourceId = resourceId,
                Name = string.IsNullOrEmpty(resource.Metadata.Name) ? resourceId : resource.Metadata.Name,
                Title = resource.Metadata.Title,
                ServiceId = serviceId
            });
        }
    }
}

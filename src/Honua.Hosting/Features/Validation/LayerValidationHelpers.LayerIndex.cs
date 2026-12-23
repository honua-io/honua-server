// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using AccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Infrastructure.Validation;

internal static partial class LayerValidationHelpers
{
    private static IResult CreateProtocolError(
        HttpContext context,
        ValidationProtocol protocol,
        (string Message, int StatusCode) error)
        => protocol switch
        {
            ValidationProtocol.OData => CreateODataError(context, error.Message, error.StatusCode),
            ValidationProtocol.OgcFeatures => CreateOgcError(context, error.Message, error.StatusCode),
            ValidationProtocol.ProblemJson => CreateProblemJsonError(context, error.Message, error.StatusCode),
            _ => error.StatusCode == StatusCodes.Status409Conflict
                ? StandardErrorHelpers.CreateConflict(context, error.Message)
                : StandardErrorHelpers.CreateNotFound(context, error.Message),
        };

    private static MetadataV2ValidationResult? TryCreateAmbiguousLayerResult(
        HttpContext context,
        string? ambiguityError,
        ValidationProtocol? protocol = null)
    {
        if (ambiguityError is null)
        {
            return null;
        }

        var error = protocol is { } targetProtocol
            ? CreateProtocolError(context, targetProtocol, (ambiguityError, StatusCodes.Status409Conflict))
            : StandardErrorHelpers.CreateConflict(context, ambiguityError);
        return new MetadataV2ValidationResult(false, null, null, null, error);
    }

    private readonly record struct StorageCandidateLookup
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required int LayerId { get; init; }
        public string? RequiredProtocol { get; init; }
        public AuthorizationOperation Operation { get; init; }
        public required List<MetadataV2Layer> Candidates { get; init; }
    }

    internal static async Task<(MetadataV2Layer? Publication, MetadataV2Object? Resource, MetadataV2Service? Service, string? AmbiguityError)>
        ResolveV2TripleAsync(
            HttpContext context,
            (MetadataV2GraphSnapshot Snapshot, int LayerId, string? RequiredProtocol, AuthorizationOperation Operation) lookup,
            CancellationToken cancellationToken)
    {
        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
        var storageCandidates = lookup.Snapshot.PublicationsForStorageLayer(lookup.LayerId)
            .Where(p => IsPublicationVisibleToTenant(lookup.Snapshot, p, tenantId))
            .ToList();
        if (storageCandidates.Count > 0)
        {
            var storageLookup = new StorageCandidateLookup
            {
                Snapshot = lookup.Snapshot,
                LayerId = lookup.LayerId,
                RequiredProtocol = lookup.RequiredProtocol,
                Operation = lookup.Operation,
                Candidates = storageCandidates,
            };
            return await SelectStorageTripleAsync(context, storageLookup, cancellationToken).ConfigureAwait(false);
        }

        var resolved = ResolveV2TripleForTenant(
            lookup.Snapshot,
            lookup.LayerId,
            lookup.RequiredProtocol,
            tenantId,
            applyTenantScope: true);
        if (resolved.AmbiguityError is null && !lookup.Snapshot.Graph.Publications
            .Where(layer => layer.LayerIndex == lookup.LayerId && lookup.Snapshot.IsRoutable(layer))
            .Skip(1)
            .Any())
        {
            return resolved;
        }

        var readable = await ResolveAmongReadableIndexCandidatesAsync(context, lookup, cancellationToken).ConfigureAwait(false);
        return resolved.AmbiguityError is null && readable is (null, _, _, null) ? resolved : readable;
    }

    // When multiple distinct resources share a storage layer id, prefer one the caller can perform the requested
    // operation on, keeping protocol preference ahead of exact layer-index preference.
    private static async Task<(MetadataV2Layer? Publication, MetadataV2Object? Resource, MetadataV2Service? Service, string? AmbiguityError)>
        SelectStorageTripleAsync(
            HttpContext context,
            StorageCandidateLookup lookup,
            CancellationToken cancellationToken)
    {
        var protocolCandidates = FilterByRequiredProtocol(lookup.Snapshot, lookup.Candidates, lookup.RequiredProtocol);
        // Check accessibility whenever multiple protocol-matched publications exist, even for one resource,
        // because one service policy may allow access while a preferred publication type does not.
        if (protocolCandidates.Count <= 1)
        {
            return SelectTripleFromCandidates(lookup.Snapshot, protocolCandidates, lookup.RequiredProtocol);
        }

        var accessible = await FilterAccessiblePublicationsAsync(
            context, (lookup.Snapshot, protocolCandidates, lookup.Operation), cancellationToken).ConfigureAwait(false);
        // A caller who may read none of them is told so by the access check, not that the layers differ.
        EnsureLayerIdNamesOneView(lookup.Snapshot, accessible, lookup.LayerId);
        return SelectTripleForLayerId(lookup.Snapshot, accessible.Count > 0 ? accessible : protocolCandidates, lookup.LayerId, lookup.RequiredProtocol);
    }

    // One dataset can be published as several layers, so every read of a layer id has to choose the same one.
    internal static (MetadataV2Layer? Publication, MetadataV2Object? Resource, MetadataV2Service? Service, string? AmbiguityError)
        SelectTripleForLayerId(
            MetadataV2GraphSnapshot snapshot,
            List<MetadataV2Layer> readableLayers,
            int layerId,
            string? requiredProtocol)
    {
        return SelectTripleFromCandidates(snapshot, LayersNamedBy(snapshot, readableLayers, layerId), requiredProtocol);
    }

    private static List<MetadataV2Layer> LayersNamedBy(MetadataV2GraphSnapshot snapshot, List<MetadataV2Layer> readableLayers, int layerId)
    {
        var exactIndex = readableLayers.Where(p => p.LayerIndex == layerId).ToList();
        return LayersMeant(snapshot, exactIndex.Count > 0 ? exactIndex : readableLayers);
    }

    // A name or number that several layers of a dataset share means the primary one when those layers show different rows.
    private static List<MetadataV2Layer> LayersMeant(MetadataV2GraphSnapshot snapshot, List<MetadataV2Layer> sameName)
    {
        bool IsPrimary(MetadataV2Layer layer) => LayerReadSecurityTarget.IsPrimary(snapshot, layer);

        return sameName.Count < 2
            ? sameName
            :
            [
                .. sameName.GroupBy(static layer => layer.ResourceId, StringComparer.Ordinal)
                    .SelectMany(layers => layers.Any(IsPrimary) && ViewsOf(snapshot, layers).Skip(1).Any()
                        ? layers.Where(IsPrimary)
                        : layers),
            ];
    }

    private static IEnumerable<(string DatasetId, string Filters)> ViewsOf(MetadataV2GraphSnapshot snapshot, IEnumerable<MetadataV2Layer> layers)
        => layers
            .Select(layer => (Layer: layer, Resource: snapshot.ResolveResource(layer)))
            .Where(static candidate => candidate.Resource is not null)
            .Select(candidate => LayerReadSecurityTarget.ViewOf(snapshot, candidate.Resource!, candidate.Layer))
            .Distinct();

    // When no single primary layer decides, a shared name or number does not say which layer the request is for.
    internal static void EnsureLayerIdNamesOneView(MetadataV2GraphSnapshot snapshot, List<MetadataV2Layer> readableLayers, int layerId)
        => EnsureOneViewOfEachDataset(snapshot, LayersNamedBy(snapshot, readableLayers, layerId));

    private static void EnsureOneViewOfEachDataset(MetadataV2GraphSnapshot snapshot, List<MetadataV2Layer> candidates)
    {
        var divided = candidates.Count < 2
            ? null
            : ViewsOf(snapshot, candidates)
                .GroupBy(static view => view.DatasetId, StringComparer.Ordinal)
                .FirstOrDefault(static views => views.Skip(1).Any());
        if (divided is not null)
        {
            throw new PublishedLayerNotNamedException(divided.Key);
        }
    }

    // For a request that names a dataset by a relationship. The first layer wins among those that show the same rows.
    internal static MetadataV2Layer? SelectLayerMeant(MetadataV2GraphSnapshot snapshot, List<MetadataV2Layer> readableLayers)
    {
        var meant = LayersMeant(snapshot, readableLayers);
        EnsureOneViewOfEachDataset(snapshot, meant);
        return meant.FirstOrDefault();
    }

    // Which of the layers with one name or number the caller means, of those the caller may read.
    internal static async Task<(IReadOnlyList<MetadataV2Layer> Layers, bool ShowTheSameRows)> FindReadableLayersMeantAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        List<MetadataV2Layer> sameName,
        CancellationToken cancellationToken)
    {
        var meant = LayersMeant(snapshot, await FilterAccessiblePublicationsAsync(
            context, (snapshot, sameName, AuthorizationOperation.Query), cancellationToken).ConfigureAwait(false));
        return (meant, !ViewsOf(snapshot, meant).Skip(1).Any());
    }

    // Whether the caller may read the dataset with this storage layer number through at least one of its layers.
    internal static async Task<LayerReadAccessResult> EvaluateAnyLayerReadAccessAsync(
        HttpContext context,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        var snapshot = await GetV2SnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        if (snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId) is not { } resource)
        {
            return new LayerReadAccessResult(NotFound: true, default, null, null);
        }

        var readable = await FilterAccessiblePublicationsAsync(
            context,
            (snapshot, [.. snapshot.Index.PublicationsByResource[resource.Metadata.Id].Where(snapshot.IsRoutable)], AuthorizationOperation.Query),
            cancellationToken).ConfigureAwait(false);
        if (readable.Count == 0)
        {
            return new LayerReadAccessResult(NotFound: true, default, null, null);
        }

        var visible = await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, resource, cancellationToken).ConfigureAwait(false);
        var decision = visible is null ? AccessDecision.Forbidden(AccessPolicyHelpers.AccessForbiddenMessage) : AccessDecision.Allowed();
        return new LayerReadAccessResult(NotFound: false, decision, visible, snapshot.Index.ServicesById.GetValueOrDefault(readable[0].ServiceId));
    }

    // Whether a number that these layers share leads to this layer for every caller who may read it, whichever of the
    // other layers that caller may read too.
    internal static bool LayerIdAlwaysLeadsTo(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer layer,
        IEnumerable<MetadataV2Layer> sameId,
        int layerId)
        => AlwaysLeadsTo(snapshot, layer, sameId, layers => LayersNamedBy(snapshot, layers, layerId));

    private static bool DatasetNameAlwaysLeadsTo(MetadataV2GraphSnapshot snapshot, MetadataV2Layer layer)
        => AlwaysLeadsTo(
            snapshot, layer, snapshot.Index.PublicationsByResource[layer.ResourceId], layers => LayersMeant(snapshot, layers));

    private static bool AlwaysLeadsTo(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer layer,
        IEnumerable<MetadataV2Layer> sameName,
        Func<List<MetadataV2Layer>, List<MetadataV2Layer>> selectMeant)
    {
        var sameDataset = sameName.Where(candidate => candidate.ResourceId == layer.ResourceId && snapshot.IsRoutable(candidate)).ToList();
        if (!ViewsOf(snapshot, sameDataset).Skip(1).Any())
        {
            return true;
        }

        var meant = selectMeant(sameDataset);
        return meant.Contains(layer) && !ViewsOf(snapshot, meant).Skip(1).Any();
    }

    // The access check ran on this layer. A name it shares with other layers must not have meant one that shows other rows.
    internal static async Task EnsureNameLeadsToAsync(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, MetadataV2Layer Publication, AuthorizationOperation Operation) chosen,
        (string CollectionId, string? RequiredProtocol) request,
        CancellationToken cancellationToken)
    {
        var (snapshot, publication, operation) = chosen;
        if (string.Equals(publication.Metadata.Id, request.CollectionId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var isNamedItself = IsNamedItself(publication, request.CollectionId);
        var sameName = snapshot.Index.PublicationsByResource[publication.ResourceId]
            .Where(candidate => MatchesCollectionCandidate(snapshot, candidate, request.CollectionId)
                && IsNamedItself(candidate, request.CollectionId) == isNamedItself
                && TenantScopeHelpers.IsPublicationVisible(
                    context, candidate, snapshot.ResolveResource(candidate), snapshot.Index.ServicesById.GetValueOrDefault(candidate.ServiceId)))
            .ToList();
        if (sameName.Count < 2)
        {
            return;
        }

        var readable = FilterByRequiredProtocol(
            snapshot,
            await FilterAccessiblePublicationsAsync(context, (snapshot, sameName, operation), cancellationToken).ConfigureAwait(false),
            request.RequiredProtocol);
        var named = int.TryParse(request.CollectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId)
            ? LayersNamedBy(snapshot, readable, layerId)
            : readable;
        if (!SharedNameLeadsTo(snapshot, publication, snapshot.ResolveResource(publication)!, named))
        {
            throw new PublishedLayerNotNamedException(publication.ResourceId);
        }
    }

    // Whether a name that these layers share leads to this layer, or to one that shows the same rows.
    private static bool SharedNameLeadsTo(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer layer,
        MetadataV2Object resource,
        IEnumerable<MetadataV2Layer> sameName)
    {
        var view = LayerReadSecurityTarget.ViewOf(snapshot, resource, layer);
        return ViewsOf(snapshot, LayersMeant(
                snapshot,
                [.. sameName.Where(candidate => candidate.ResourceId == layer.ResourceId && snapshot.IsRoutable(candidate))]))
            .All(meant => meant == view);
    }

    private static List<MetadataV2Layer> FilterByRequiredProtocol(
        MetadataV2GraphSnapshot snapshot,
        List<MetadataV2Layer> candidates,
        string? requiredProtocol)
    {
        if (string.IsNullOrWhiteSpace(requiredProtocol))
        {
            return candidates;
        }

        var matched = candidates
            .Where(p => snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var service) &&
                        MetadataV2ServiceProtocols.IsProtocolEnabled(service, p, requiredProtocol))
            .ToList();
        return matched.Count > 0 ? matched : candidates;
    }

    private static bool HasMultipleDistinctResources(List<MetadataV2Layer> candidates) =>
        candidates.Select(static p => p.ObjectId).Distinct(StringComparer.Ordinal).Skip(1).Any();

    private static bool IsPublicationVisibleToTenant(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string? tenantId)
    {
        var resource = snapshot.ResolveResource(publication);
        var service = snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var resolvedService)
            ? resolvedService
            : null;
        return MetadataV2TenantVisibility.IsVisibleToTenant(publication, resource, service, tenantId);
    }

    // Only layers the caller may access decide whether a layer index is ambiguous, so a hidden layer is never disclosed.
    private static async Task<(MetadataV2Layer? Publication, MetadataV2Object? Resource, MetadataV2Service? Service, string? AmbiguityError)>
        ResolveAmongReadableIndexCandidatesAsync(
            HttpContext context,
            (MetadataV2GraphSnapshot Snapshot, int LayerId, string? RequiredProtocol, AuthorizationOperation Operation) lookup,
            CancellationToken cancellationToken)
    {
        var accessible = new List<MetadataV2Layer>();
        foreach (var candidate in lookup.Snapshot.Graph.Publications)
        {
            if (candidate.LayerIndex == lookup.LayerId
                && lookup.Snapshot.IsRoutable(candidate)
                && await IsAccessiblePublicationAsync(context, (lookup.Snapshot, candidate, lookup.Operation), cancellationToken).ConfigureAwait(false))
            {
                accessible.Add(candidate);
            }
        }

        if (accessible.Count == 0)
        {
            return (null, null, null, null);
        }

        accessible = LayersMeant(lookup.Snapshot, FilterByRequiredProtocol(lookup.Snapshot, accessible, lookup.RequiredProtocol));
        EnsureOneViewOfEachDataset(lookup.Snapshot, accessible);
        var ambiguity = CheckAmbiguousLayerCandidates(lookup.Snapshot, accessible, (lookup.LayerId, lookup.RequiredProtocol));
        return ambiguity is not null
            ? (null, null, null, ambiguity)
            : SelectTripleFromCandidates(lookup.Snapshot, accessible, lookup.RequiredProtocol);
    }

    private static async Task<bool> IsAccessiblePublicationAsync(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, MetadataV2Layer Publication, AuthorizationOperation Operation) target,
        CancellationToken cancellationToken)
    {
        var (snapshot, publication, operation) = target;
        var resource = snapshot.ResolveResource(publication);
        var service = snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var resolvedService)
            ? resolvedService
            : null;
        return resource is not null
            && TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service)
            && await AccessPolicyHelpers.IsResourceAccessibleAsync(
                context, resource, service, operation, cancellationToken).ConfigureAwait(false)
            && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                context, resource, cancellationToken).ConfigureAwait(false) is not null;
    }

    internal static (MetadataV2Layer? Publication, MetadataV2Object? Resource, MetadataV2Service? Service, string? AmbiguityError)
        ResolveV2TripleForTenant(
            MetadataV2GraphSnapshot snapshot,
            int layerId,
            string? requiredProtocol,
            string? tenantId,
            bool applyTenantScope)
    {
        bool IsVisible(MetadataV2Layer p) => !applyTenantScope || IsPublicationVisibleToTenant(snapshot, p, tenantId);

        var storageCandidates = snapshot.PublicationsForStorageLayer(layerId).Where(IsVisible).ToList();
        if (storageCandidates.Count > 0)
        {
            return SelectTripleFromCandidates(snapshot, storageCandidates, requiredProtocol);
        }

        var indexCandidates = snapshot.Graph.Publications
            .Where(p => p.LayerIndex == layerId && snapshot.IsRoutable(p) && IsVisible(p))
            .ToList();
        if (indexCandidates.Count == 0)
        {
            return (null, null, null, null);
        }

        var ambiguity = CheckAmbiguousLayerCandidates(snapshot, indexCandidates, (layerId, requiredProtocol));
        return ambiguity is not null
            ? (null, null, null, ambiguity)
            : SelectTripleFromCandidates(snapshot, indexCandidates, requiredProtocol);
    }

    private static async Task<(MetadataV2Layer? Publication, string? AmbiguityError)> TryResolveNumericCollectionAsync(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, string CollectionId, string? RequiredProtocol, Func<MetadataV2Layer, bool> IsVisible, AuthorizationOperation Operation) lookup,
        CancellationToken cancellationToken)
    {
        var (snapshot, collectionId, requiredProtocol, isVisible, operation) = lookup;
        if (!int.TryParse(collectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId))
        {
            return (null, null);
        }

        var storageCandidates = snapshot.PublicationsForStorageLayer(numericId).Where(isVisible).ToList();
        if (storageCandidates.Count > 0)
        {
            var storageLookup = new StorageCandidateLookup
            {
                Snapshot = snapshot,
                LayerId = numericId,
                RequiredProtocol = requiredProtocol,
                Operation = operation,
                Candidates = storageCandidates,
            };
            var (pub, _, _, _) = await SelectStorageTripleAsync(context, storageLookup, cancellationToken).ConfigureAwait(false);
            return (pub, null);
        }

        // Only fall back to LayerIndex for synthetic publications without a storage layer id;
        // storage-backed layers advertise their storage layer id and must 404 when deleted or disabled.
        var indexCandidates = snapshot.Graph.Publications
            .Where(p => p.LayerIndex == numericId && snapshot.ResolveStorageLayerId(p) is null && isVisible(p))
            .ToList();
        return await ResolveNumericIndexCandidatesAsync(
            context, (snapshot, numericId, requiredProtocol, indexCandidates, operation), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(MetadataV2Layer? Publication, string? AmbiguityError)> ResolveNumericIndexCandidatesAsync(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, int NumericId, string? RequiredProtocol, List<MetadataV2Layer> Candidates, AuthorizationOperation Operation) lookup,
        CancellationToken cancellationToken)
    {
        var (snapshot, numericId, requiredProtocol, candidates, operation) = lookup;
        if (candidates.Count == 0)
        {
            return (null, null);
        }

        if (CheckAmbiguousLayerCandidates(snapshot, candidates, (numericId, requiredProtocol)) is not null)
        {
            candidates = await FilterAccessiblePublicationsAsync(
                context, (snapshot, candidates, operation), cancellationToken).ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                return (null, null);
            }

            if (CheckAmbiguousLayerCandidates(snapshot, candidates, (numericId, requiredProtocol)) is { } readableAmbiguity)
            {
                return (null, readableAmbiguity);
            }
        }

        var (matched, _, _, _) = SelectTripleFromCandidates(snapshot, candidates, requiredProtocol);
        return (matched, null);
    }

    private static async Task<List<MetadataV2Layer>> FilterAccessiblePublicationsAsync(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, List<MetadataV2Layer> Candidates, AuthorizationOperation Operation) lookup,
        CancellationToken cancellationToken)
    {
        var accessible = new List<MetadataV2Layer>(lookup.Candidates.Count);
        foreach (var candidate in lookup.Candidates)
        {
            if (await IsAccessiblePublicationAsync(context, (lookup.Snapshot, candidate, lookup.Operation), cancellationToken).ConfigureAwait(false))
            {
                accessible.Add(candidate);
            }
        }

        return accessible;
    }

    private static string? CheckAmbiguousLayerCandidates(
        MetadataV2GraphSnapshot snapshot,
        List<MetadataV2Layer> candidates,
        (int LayerId, string? RequiredProtocol) lookup)
    {
        var effective = FilterByRequiredProtocol(snapshot, candidates, lookup.RequiredProtocol);
        if (!HasMultipleDistinctResources(effective))
        {
            return null;
        }

        var serviceNames = effective
            .Select(p => snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var service)
                && !string.IsNullOrWhiteSpace(service.Metadata.Name)
                    ? service.Metadata.Name
                    : p.ServiceId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .Select(static name => $"'{name}'");
        return $"Layer index {lookup.LayerId} is ambiguous across multiple services ({string.Join(", ", serviceNames)}). Use the storage layer id or a service-scoped route.";
    }

    private static (MetadataV2Layer Publication, MetadataV2Service Service)[] ResolveVisibleProtocolCandidates(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        (int LayerId, string? RequiredProtocol) lookup)
    {
        var byStorage = snapshot.PublicationsForStorageLayer(lookup.LayerId)
            .Select(p => (Publication: p, Service: ResolveVisibleProtocolService(context, snapshot, p, lookup.RequiredProtocol)))
            .Where(static candidate => candidate.Service is not null)
            .Select(static candidate => (candidate.Publication, candidate.Service!))
            .ToArray();
        if (byStorage.Length > 0)
        {
            return byStorage;
        }

        var byIndex = snapshot.Graph.Publications
            .Where(p => p.LayerIndex == lookup.LayerId && snapshot.IsRoutable(p))
            .Select(p => (Publication: p, Service: ResolveVisibleProtocolService(context, snapshot, p, lookup.RequiredProtocol)))
            .Where(static candidate => candidate.Service is not null)
            .Select(static candidate => (candidate.Publication, candidate.Service!))
            .ToArray();
        return byIndex.Select(static c => c.Publication.ObjectId).Distinct(StringComparer.Ordinal).Skip(1).Any()
            ? []
            : byIndex;
    }

    public static IReadOnlyDictionary<string, MetadataV2Service> BuildPrimaryServiceMapByResourceV2(
        MetadataV2GraphSnapshot snapshot,
        string? requiredProtocol = null,
        IEnumerable<MetadataV2Layer>? publications = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var byResource = new Dictionary<string, (MetadataV2Layer Publication, MetadataV2Service Service)>(StringComparer.Ordinal);
        foreach (var pub in publications ?? snapshot.Graph.Publications)
        {
            if (!pub.LayerIndex.HasValue || string.IsNullOrWhiteSpace(pub.ObjectId) || !snapshot.IsRoutable(pub))
            {
                continue;
            }
            if (!snapshot.Index.ServicesById.TryGetValue(pub.ServiceId, out var service))
            {
                continue;
            }
            if (!byResource.TryGetValue(pub.ObjectId, out var existing) ||
                ShouldReplacePrimaryCandidate(existing, (pub, service), requiredProtocol))
            {
                byResource[pub.ObjectId] = (pub, service);
            }
        }

        return byResource.ToDictionary(kv => kv.Key, kv => kv.Value.Service, StringComparer.Ordinal);
    }

    private static bool ShouldReplacePrimaryCandidate(
        (MetadataV2Layer Publication, MetadataV2Service Service) existing,
        (MetadataV2Layer Publication, MetadataV2Service Service) candidate,
        string? requiredProtocol)
    {
        var hasProtocolGate = !string.IsNullOrWhiteSpace(requiredProtocol);
        var existingMatches = hasProtocolGate && MetadataV2ServiceProtocols.IsProtocolEnabled(existing.Service, existing.Publication, requiredProtocol!);
        var candidateMatches = hasProtocolGate && MetadataV2ServiceProtocols.IsProtocolEnabled(candidate.Service, candidate.Publication, requiredProtocol!);
        if (candidateMatches != existingMatches)
        {
            return candidateMatches;
        }

        if (candidate.Publication.IsPrimary != existing.Publication.IsPrimary)
        {
            return candidate.Publication.IsPrimary;
        }

        return string.Compare(candidate.Service.Metadata.Name, existing.Service.Metadata.Name, StringComparison.OrdinalIgnoreCase) < 0;
    }
}

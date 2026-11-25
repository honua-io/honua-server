// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Frozen;
using System.Collections.Immutable;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Metadata.Domain.V2;

public sealed class MetadataV2GraphIndex
{
    private MetadataV2GraphIndex() { }

    public IReadOnlyDictionary<string, MetadataV2Catalog> CatalogsById { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2Object> ResourcesById { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2Object> ResourcesByName { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2Connection> ConnectionsById { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2StorageBinding> StorageBindingsById { get; private init; } = null!;

    public ILookup<string, MetadataV2StorageBinding> StorageBindingsByResource { get; private init; } = null!;

    public IReadOnlyDictionary<int, MetadataV2StorageBinding> StorageBindingsByStorageLayerId { get; private init; } = null!;

    public IReadOnlyDictionary<int, MetadataV2Object> ResourcesByStorageLayerId { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2Service> ServicesById { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2Service> ServicesByName { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2Layer> PublicationsById { get; private init; } = null!;

    public ILookup<string, MetadataV2Layer> PublicationsByService { get; private init; } = null!;

    public ILookup<string, MetadataV2Layer> PublicationsByResource { get; private init; } = null!;

    public IReadOnlyDictionary<string, ImmutableArray<string>> ServiceNamesByResource { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2ProjectionProfile> ProjectionProfilesById { get; private init; } = null!;

    public ILookup<string, MetadataV2ProjectionProfile> ProjectionProfilesByTarget { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2Policy> PoliciesById { get; private init; } = null!;

    public IReadOnlyDictionary<string, MetadataV2Role> RolesById { get; private init; } = null!;

    public ILookup<string, MetadataV2Object> ResourcesByStyleResourceId { get; private init; } = null!;

    public FrozenSet<string> RoutablePublicationIds { get; private set; } = null!;

    public FrozenDictionary<int, ImmutableArray<MetadataV2Layer>> RoutablePublicationsByStorageLayerId { get; private set; } = null!;

    public FrozenDictionary<int, ImmutableArray<MetadataV2Layer>> RoutablePublicationsByLayerIndex { get; private set; } = null!;

    public FrozenDictionary<(string ServiceId, int LayerIndex), MetadataV2Layer> RoutablePublicationsByServiceAndLayerIndex { get; private set; } = null!;

    internal FrozenDictionary<string, ImmutableArray<MetadataV2StorageBinding>> StorageBindingsByResourceMap { get; private init; } = null!;

    internal FrozenDictionary<string, ImmutableArray<MetadataV2Layer>> PublicationsByServiceMap { get; private init; } = null!;

    internal FrozenDictionary<string, FrozenDictionary<string, MetadataV2Layer>> RoutablePublicationsByServiceAndIdentifier { get; private set; } = null!;

    internal FrozenDictionary<int, int?> StorageSridByStorageLayerId { get; private set; } = null!;

    internal FrozenSet<int> InvalidOrAmbiguousStorageSridLayerIds { get; private set; } = null!;

    public static MetadataV2GraphIndex Build(MetadataV2Graph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        return BuildIndexes(graph);
    }

    private static MetadataV2GraphIndex BuildIndexes(MetadataV2Graph graph)
    {
        var (resourcesById, resourcesByName) = IndexResources(graph);
        var connectionsById = IndexById(graph.Connections, connection => connection.Metadata.Id);
        var (bindingsById, bindingsByResource, bindingsByLayerId, resourcesByLayerId) =
            IndexStorageBindings(graph, resourcesById);
        var (servicesById, servicesByName) = IndexServices(graph);
        var (publicationsById, publicationsByService, publicationsByResource) = IndexPublications(graph);
        var (profilesById, profilesByTarget) = IndexProjectionProfiles(graph);
        var index = new MetadataV2GraphIndex
        {
            CatalogsById = IndexById(graph.Catalogs, catalog => catalog.Metadata.Id),
            ResourcesById = resourcesById,
            ResourcesByName = resourcesByName,
            ConnectionsById = connectionsById,
            StorageBindingsById = bindingsById,
            StorageBindingsByResourceMap = bindingsByResource,
            StorageBindingsByResource = new FrozenLookup<string, MetadataV2StorageBinding>(bindingsByResource),
            StorageBindingsByStorageLayerId = bindingsByLayerId,
            ResourcesByStorageLayerId = resourcesByLayerId,
            ServicesById = servicesById,
            ServicesByName = servicesByName,
            PublicationsById = publicationsById.ToFrozenDictionary(StringComparer.Ordinal),
            PublicationsByServiceMap = publicationsByService,
            PublicationsByService = new FrozenLookup<string, MetadataV2Layer>(publicationsByService),
            PublicationsByResource = new FrozenLookup<string, MetadataV2Layer>(publicationsByResource),
            ServiceNamesByResource = IndexServiceNames(publicationsById, servicesById),
            ProjectionProfilesById = profilesById,
            ProjectionProfilesByTarget = new FrozenLookup<string, MetadataV2ProjectionProfile>(profilesByTarget),
            PoliciesById = IndexById(graph.Policies, policy => policy.Metadata.Id),
            RolesById = IndexById(graph.Roles, role => role.Metadata.Id),
            ResourcesByStyleResourceId = new FrozenLookup<string, MetadataV2Object>(IndexResourceStyles(graph))
        };
        index.IndexRouting(graph, publicationsById);
        return index;
    }

    private void IndexRouting(MetadataV2Graph graph, Dictionary<string, MetadataV2Layer> publicationsById)
    {
        var sources = new PublicationRoutingSources
        {
            ServicesById = ServicesById,
            ResourcesById = ResourcesById,
            BindingsById = StorageBindingsById,
            BindingsByResource = StorageBindingsByResourceMap,
            ConnectionsById = ConnectionsById
        };
        var routes = IndexRoutablePublications(graph, publicationsById, sources);
        RoutablePublicationIds = routes.Ids;
        RoutablePublicationsByStorageLayerId = routes.ByStorageLayerId;
        RoutablePublicationsByLayerIndex = routes.ByLayerIndex;
        RoutablePublicationsByServiceAndLayerIndex = routes.ByServiceAndLayerIndex;
        RoutablePublicationsByServiceAndIdentifier = routes.ByServiceAndIdentifier;
        (StorageSridByStorageLayerId, InvalidOrAmbiguousStorageSridLayerIds) =
            IndexStorageSrids(graph, ResourcesByStorageLayerId);
    }

    private static FrozenDictionary<string, T> IndexById<T>(IEnumerable<T> items, Func<T, string> getId)
    {
        // First-wins on duplicate Metadata.Id values: graph validation surfaces duplicates as soft
        // errors rather than preventing persistence, so loading a graph with duplicate ids (e.g. a
        // hand-edited file fixture or a legacy snapshot) must not crash with an opaque
        // ArgumentException from ToDictionary. The TryAdd strategy here matches the documented
        // strategy on the name / storage-layer-id maps below and keeps the index deterministic
        // even on a bad graph.
        var byId = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            byId.TryAdd(getId(item), item);
        }

        return byId.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static (FrozenDictionary<string, MetadataV2Object> ById, FrozenDictionary<string, MetadataV2Object> ByName)
        IndexResources(MetadataV2Graph graph)
    {
        var resourcesById = new Dictionary<string, MetadataV2Object>(graph.Resources.Count, StringComparer.Ordinal);
        foreach (var r in graph.Resources) resourcesById.TryAdd(r.Metadata.Id, r);

        // Multiple resources may share the same display name (different IDs / namespaces).
        // First-wins keeps the index deterministic and avoids ArgumentException on construction.
        var resourcesByName = new Dictionary<string, MetadataV2Object>(graph.Resources.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var r in graph.Resources)
        {
            if (!string.IsNullOrEmpty(r.Metadata.Name))
            {
                resourcesByName.TryAdd(r.Metadata.Name, r);
            }
        }

        return (resourcesById.ToFrozenDictionary(StringComparer.Ordinal),
            resourcesByName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
    }

    private static (
        FrozenDictionary<string, MetadataV2StorageBinding> ById,
        FrozenDictionary<string, ImmutableArray<MetadataV2StorageBinding>> ByResource,
        FrozenDictionary<int, MetadataV2StorageBinding> ByLayerId,
        FrozenDictionary<int, MetadataV2Object> ResourcesByLayerId)
        IndexStorageBindings(MetadataV2Graph graph, FrozenDictionary<string, MetadataV2Object> resourcesById)
    {
        var storageBindingsById = new Dictionary<string, MetadataV2StorageBinding>(graph.StorageBindings.Count, StringComparer.Ordinal);
        var storageBindingsByResourceBuilders = new Dictionary<string, ImmutableArray<MetadataV2StorageBinding>.Builder>(StringComparer.Ordinal);
        var storageBindingsByStorageLayerId = new Dictionary<int, MetadataV2StorageBinding>();
        var resourcesByStorageLayerId = new Dictionary<int, MetadataV2Object>();
        foreach (var binding in graph.StorageBindings)
        {
            storageBindingsById.TryAdd(binding.Metadata.Id, binding);
            AddToGroupedMap(storageBindingsByResourceBuilders, binding.ResourceId, binding);

            if (binding.StorageLayerId.HasValue)
            {
                var storageLayerId = binding.StorageLayerId.GetValueOrDefault();
                // First-wins on numeric storage-layer collisions keeps the index deterministic.
                storageBindingsByStorageLayerId.TryAdd(storageLayerId, binding);
                if (resourcesById.TryGetValue(binding.ResourceId, out var resource))
                {
                    resourcesByStorageLayerId.TryAdd(storageLayerId, resource);
                }
            }
        }

        var storageBindingsByResourceMap = FreezeGroupedMap(storageBindingsByResourceBuilders, StringComparer.Ordinal);

        return (storageBindingsById.ToFrozenDictionary(StringComparer.Ordinal),
            storageBindingsByResourceMap, storageBindingsByStorageLayerId.ToFrozenDictionary(),
            resourcesByStorageLayerId.ToFrozenDictionary());
    }

    private static (FrozenDictionary<string, MetadataV2Service> ById, FrozenDictionary<string, MetadataV2Service> ByName)
        IndexServices(MetadataV2Graph graph)
    {
        var servicesById = new Dictionary<string, MetadataV2Service>(graph.Services.Count, StringComparer.Ordinal);
        var servicesByName = new Dictionary<string, MetadataV2Service>(graph.Services.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var s in graph.Services)
        {
            servicesById.TryAdd(s.Metadata.Id, s);
            // Multiple V2 services may share the same display name when the same logical
            // service is exposed through multiple protocols (e.g. an OGC API Features
            // service + an Esri Feature Service for the same dataset). First-wins keeps
            // the index deterministic; consumers that need ambiguity-aware routing use
            // BuildPrimaryServiceMapV2 instead.
            if (!string.IsNullOrEmpty(s.Metadata.Name))
            {
                servicesByName.TryAdd(s.Metadata.Name, s);
            }
        }

        return (servicesById.ToFrozenDictionary(StringComparer.Ordinal),
            servicesByName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
    }

    private static (
        Dictionary<string, MetadataV2Layer> ById,
        FrozenDictionary<string, ImmutableArray<MetadataV2Layer>> ByService,
        FrozenDictionary<string, ImmutableArray<MetadataV2Layer>> ByResource)
        IndexPublications(MetadataV2Graph graph)
    {
        var publicationsById = new Dictionary<string, MetadataV2Layer>(graph.Publications.Count, StringComparer.Ordinal);
        var publicationsByServiceBuilders = new Dictionary<string, ImmutableArray<MetadataV2Layer>.Builder>(StringComparer.Ordinal);
        var publicationsByResourceBuilders = new Dictionary<string, ImmutableArray<MetadataV2Layer>.Builder>(StringComparer.Ordinal);
        foreach (var p in graph.Publications)
        {
            publicationsById.TryAdd(p.Metadata.Id, p);
            AddToGroupedMap(publicationsByServiceBuilders, p.ServiceId, p);
            AddToGroupedMap(publicationsByResourceBuilders, p.ResourceId, p);
        }

        var publicationsByServiceMap = FreezeGroupedMap(publicationsByServiceBuilders, StringComparer.Ordinal);
        var publicationsByResourceMap = FreezeGroupedMap(publicationsByResourceBuilders, StringComparer.Ordinal);

        return (publicationsById, publicationsByServiceMap, publicationsByResourceMap);
    }

    private static FrozenDictionary<string, ImmutableArray<string>> IndexServiceNames(
        IReadOnlyDictionary<string, MetadataV2Layer> publicationsById,
        FrozenDictionary<string, MetadataV2Service> servicesById)
    {
        // Resolve immutable security source names once, retaining first-wins duplicate IDs and all scopes.
        var serviceNameSets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var publication in publicationsById.Values)
        {
            if (!servicesById.TryGetValue(publication.ServiceId, out var service) ||
                string.IsNullOrWhiteSpace(service.Metadata.Name))
            {
                continue;
            }

            if (!serviceNameSets.TryGetValue(publication.ResourceId, out var names))
            {
                names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                serviceNameSets.Add(publication.ResourceId, names);
            }

            names.Add(service.Metadata.Name);
        }

        return serviceNameSets.ToFrozenDictionary(
            pair => pair.Key, pair => pair.Value.ToImmutableArray(), StringComparer.Ordinal);
    }

    private static (
        FrozenDictionary<string, MetadataV2ProjectionProfile> ById,
        FrozenDictionary<string, ImmutableArray<MetadataV2ProjectionProfile>> ByTarget)
        IndexProjectionProfiles(MetadataV2Graph graph)
    {
        var projectionProfilesById = new Dictionary<string, MetadataV2ProjectionProfile>(graph.ProjectionProfiles.Count, StringComparer.Ordinal);
        var projectionProfilesByTargetBuilders = new Dictionary<string, ImmutableArray<MetadataV2ProjectionProfile>.Builder>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in graph.ProjectionProfiles)
        {
            projectionProfilesById.TryAdd(p.Metadata.Id, p);
            AddToGroupedMap(projectionProfilesByTargetBuilders, p.Target, p);
        }

        var projectionProfilesByTargetMap = FreezeGroupedMap(projectionProfilesByTargetBuilders, StringComparer.OrdinalIgnoreCase);

        return (projectionProfilesById.ToFrozenDictionary(StringComparer.Ordinal), projectionProfilesByTargetMap);
    }

    private static FrozenDictionary<string, ImmutableArray<MetadataV2Object>> IndexResourceStyles(MetadataV2Graph graph)
    {
        // Flatten (resource, styleResourceId) pairs into a reverse lookup so
        // callers can answer "which resources use style X?" in O(1).
        var resourcesByStyleBuilders = new Dictionary<string, ImmutableArray<MetadataV2Object>.Builder>(StringComparer.Ordinal);
        foreach (var r in graph.Resources)
        {
            var styleIds = r.StyleResourceIds;
            if (styleIds.Count == 0)
            {
                continue;
            }

            for (var i = 0; i < styleIds.Count; i++)
            {
                var styleId = styleIds[i];
                if (!string.IsNullOrEmpty(styleId))
                {
                    AddToGroupedMap(resourcesByStyleBuilders, styleId, r);
                }
            }
        }

        return FreezeGroupedMap(resourcesByStyleBuilders, StringComparer.Ordinal);
    }

    private static (
        FrozenSet<string> Ids,
        FrozenDictionary<int, ImmutableArray<MetadataV2Layer>> ByStorageLayerId,
        FrozenDictionary<int, ImmutableArray<MetadataV2Layer>> ByLayerIndex,
        FrozenDictionary<(string ServiceId, int LayerIndex), MetadataV2Layer> ByServiceAndLayerIndex,
        FrozenDictionary<string, FrozenDictionary<string, MetadataV2Layer>> ByServiceAndIdentifier)
        IndexRoutablePublications(
            MetadataV2Graph graph,
            Dictionary<string, MetadataV2Layer> publicationsById,
            PublicationRoutingSources routing)
    {
        // Precompute routability and hot-path publication lookup tables once per snapshot.
        var routablePublicationIds = new HashSet<string>(StringComparer.Ordinal);
        var routableByStorageLayerBuilders = new Dictionary<int, ImmutableArray<MetadataV2Layer>.Builder>();
        var routableByLayerIndexBuilders = new Dictionary<int, ImmutableArray<MetadataV2Layer>.Builder>();
        var routableByServiceAndLayerIndex = new Dictionary<(string ServiceId, int LayerIndex), MetadataV2Layer>();
        var routableByServiceAndIdentifierBuilders = new Dictionary<string, Dictionary<string, MetadataV2Layer>>(StringComparer.Ordinal);

        foreach (var publication in graph.Publications)
        {
            var (routable, binding) = routing.Evaluate(publication);
            if (!routable)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(publication.Metadata.Id) &&
                publicationsById.TryGetValue(publication.Metadata.Id, out var canonical) &&
                ReferenceEquals(canonical, publication))
            {
                routablePublicationIds.Add(publication.Metadata.Id);
            }

            if (binding?.StorageLayerId is int storageLayerId)
            {
                AddToGroupedMap(routableByStorageLayerBuilders, storageLayerId, publication);
            }

            if (publication.LayerIndex is int layerIndex)
            {
                AddToGroupedMap(routableByLayerIndexBuilders, layerIndex, publication);
                routableByServiceAndLayerIndex.TryAdd((publication.ServiceId, layerIndex), publication);
            }

            IndexPublicationIdentifiers(routableByServiceAndIdentifierBuilders, publication);
        }

        var routablePublicationsByServiceAndIdentifier = routableByServiceAndIdentifierBuilders.ToFrozenDictionary(
            pair => pair.Key,
            pair => pair.Value.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            StringComparer.Ordinal);

        return (routablePublicationIds.ToFrozenSet(StringComparer.Ordinal),
            FreezeGroupedMap(routableByStorageLayerBuilders, EqualityComparer<int>.Default),
            FreezeGroupedMap(routableByLayerIndexBuilders, EqualityComparer<int>.Default),
            routableByServiceAndLayerIndex.ToFrozenDictionary(), routablePublicationsByServiceAndIdentifier);
    }

    private static void IndexPublicationIdentifiers(
        Dictionary<string, Dictionary<string, MetadataV2Layer>> routableByServiceAndIdentifierBuilders,
        MetadataV2Layer publication)
    {
        if (!string.IsNullOrEmpty(publication.ServiceId))
        {
            if (!routableByServiceAndIdentifierBuilders.TryGetValue(publication.ServiceId, out var identifierMap))
            {
                identifierMap = new Dictionary<string, MetadataV2Layer>(StringComparer.OrdinalIgnoreCase);
                routableByServiceAndIdentifierBuilders.Add(publication.ServiceId, identifierMap);
            }

            TryAddIdentifier(identifierMap, publication.ServiceLocalId, publication);
            TryAddIdentifier(identifierMap, publication.Path, publication);
            TryAddIdentifier(identifierMap, publication.Metadata.Name, publication);
            TryAddIdentifier(identifierMap, publication.Metadata.Id, publication);
        }
    }

    private static (FrozenDictionary<int, int?> Srids, FrozenSet<int> InvalidLayerIds)
        IndexStorageSrids(MetadataV2Graph graph, IReadOnlyDictionary<int, MetadataV2Object> resourcesByStorageLayerId)
    {
        // Precompute storage SRID per storage layer ID without throwing on incomplete or duplicate fixtures.
        var storageSridByStorageLayerId = new Dictionary<int, int?>();
        var (matchedBindingByLayerId, invalidOrAmbiguousStorageSridLayerIds) =
            MatchStorageBindings(graph, resourcesByStorageLayerId);

        foreach (var (storageLayerId, binding) in matchedBindingByLayerId)
        {
            if (binding.StorageType != MetadataV2StorageType.RelationalTable)
            {
                continue;
            }

            var resource = resourcesByStorageLayerId[storageLayerId];
            var (_, tableName) = binding.ResolveRelationalTable();
            var primaryKeyColumn = binding.ReadStringOption("primaryKeyColumn")
                ?? resource.FindPrimaryIdField()?.Name
                ?? FieldNames.ObjectId;
            var srid = binding.ReadIntOption("storageSrid")
                ?? binding.ReadIntOption("srid")
                ?? resource.Spatial?.StorageCrs?.ResolveSrid()
                ?? resource.ReadSrid();

            if (!string.IsNullOrWhiteSpace(tableName) &&
                !string.IsNullOrWhiteSpace(primaryKeyColumn) &&
                srid is not <= 0)
            {
                storageSridByStorageLayerId[storageLayerId] = srid;
            }
            else
            {
                invalidOrAmbiguousStorageSridLayerIds.Add(storageLayerId);
            }
        }

        return (storageSridByStorageLayerId.ToFrozenDictionary(), invalidOrAmbiguousStorageSridLayerIds.ToFrozenSet());
    }

    private static (Dictionary<int, MetadataV2StorageBinding> Bindings, HashSet<int> AmbiguousLayerIds)
        MatchStorageBindings(MetadataV2Graph graph, IReadOnlyDictionary<int, MetadataV2Object> resourcesByStorageLayerId)
    {
        var matchedBindingByLayerId = new Dictionary<int, MetadataV2StorageBinding>();
        var ambiguousLayerIds = new HashSet<int>();

        foreach (var binding in graph.StorageBindings)
        {
            if (binding.StorageLayerId is not int storageLayerId ||
                !resourcesByStorageLayerId.TryGetValue(storageLayerId, out var resource) ||
                !string.Equals(binding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (ambiguousLayerIds.Contains(storageLayerId))
            {
                continue;
            }

            if (!matchedBindingByLayerId.TryAdd(storageLayerId, binding))
            {
                matchedBindingByLayerId.Remove(storageLayerId);
                ambiguousLayerIds.Add(storageLayerId);
            }
        }

        return (matchedBindingByLayerId, ambiguousLayerIds);
    }

    private static void AddToGroupedMap<TKey, TValue>(
        Dictionary<TKey, ImmutableArray<TValue>.Builder> map,
        TKey key,
        TValue value)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var builder))
        {
            builder = ImmutableArray.CreateBuilder<TValue>();
            map.Add(key, builder);
        }

        builder.Add(value);
    }

    private static FrozenDictionary<TKey, ImmutableArray<TValue>> FreezeGroupedMap<TKey, TValue>(
        Dictionary<TKey, ImmutableArray<TValue>.Builder> builders,
        IEqualityComparer<TKey> comparer)
        where TKey : notnull
        => builders.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.ToImmutable(), comparer);

    private static void TryAddIdentifier(
        Dictionary<string, MetadataV2Layer> map,
        string? identifier,
        MetadataV2Layer publication)
    {
        if (!string.IsNullOrEmpty(identifier))
        {
            map.TryAdd(identifier, publication);
        }
    }

    private sealed class PublicationRoutingSources
    {
        public required IReadOnlyDictionary<string, MetadataV2Service> ServicesById { get; init; }
        public required IReadOnlyDictionary<string, MetadataV2Object> ResourcesById { get; init; }
        public required IReadOnlyDictionary<string, MetadataV2Connection> ConnectionsById { get; init; }
        public required IReadOnlyDictionary<string, MetadataV2StorageBinding> BindingsById { get; init; }
        public required FrozenDictionary<string, ImmutableArray<MetadataV2StorageBinding>> BindingsByResource { get; init; }

        public (bool Routable, MetadataV2StorageBinding? Binding) Evaluate(MetadataV2Layer publication)
        {
            if (!ServicesById.TryGetValue(publication.ServiceId, out var service) || !service.IsRoutable())
            {
                return (false, null);
            }

            ResourcesById.TryGetValue(publication.ResourceId, out var resource);
            if (!publication.IsRoutable(resource))
            {
                return (false, null);
            }

            var binding = ResolveBinding(publication, resource);
            if (binding is null)
            {
                return (true, null);
            }

            MetadataV2Connection? connection = null;
            if (!string.IsNullOrEmpty(binding.ConnectionId))
            {
                ConnectionsById.TryGetValue(binding.ConnectionId, out connection);
            }

            return (MetadataV2GraphSnapshotExtensions.IsRoutableBinding(binding, resource, connection), binding);
        }

        private MetadataV2StorageBinding? ResolveBinding(MetadataV2Layer publication, MetadataV2Object? resource)
        {
            if (!string.IsNullOrEmpty(publication.StorageBindingId) &&
                BindingsById.TryGetValue(publication.StorageBindingId, out var explicitBinding))
            {
                return explicitBinding;
            }

            if (resource is null)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(resource.PrimaryStorageBindingId) &&
                BindingsById.TryGetValue(resource.PrimaryStorageBindingId, out var primary))
            {
                return primary;
            }

            return BindingsByResource.TryGetValue(resource.Metadata.Id, out var bindings) && !bindings.IsEmpty
                ? bindings[0]
                : null;
        }
    }

    private sealed class FrozenLookup<TKey, TValue>(FrozenDictionary<TKey, ImmutableArray<TValue>> map)
        : ILookup<TKey, TValue>
        where TKey : notnull
    {
        public int Count => map.Count;

        public IEnumerable<TValue> this[TKey key]
            => map.TryGetValue(key, out var values) ? values : ImmutableArray<TValue>.Empty;

        public bool Contains(TKey key) => map.ContainsKey(key);

        public IEnumerator<IGrouping<TKey, TValue>> GetEnumerator()
        {
            foreach (var pair in map)
            {
                yield return new FrozenGrouping(pair.Key, pair.Value);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class FrozenGrouping(TKey key, ImmutableArray<TValue> values) : IGrouping<TKey, TValue>
        {
            public TKey Key => key;

            public IEnumerator<TValue> GetEnumerator() => ((IEnumerable<TValue>)values).GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}

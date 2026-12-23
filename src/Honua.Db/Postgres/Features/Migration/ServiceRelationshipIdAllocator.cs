// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.Migration;

// Assigns GeoServices relationship ids that stay unique across every layer of a target service
// while keeping reciprocal origin/destination declarations on the same id.
internal sealed class ServiceRelationshipIdAllocator
{
    private readonly Dictionary<string, HashSet<string>> _servicesByResource;
    private readonly Dictionary<string, ServiceIdState> _stateByService;

    internal ServiceRelationshipIdAllocator(MetadataV2Graph graph, IReadOnlyList<MetadataV2Object> resources)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(resources);

        var resourcesById = resources.ToDictionary(static r => r.Metadata.Id, StringComparer.Ordinal);
        _servicesByResource = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        _stateByService = new Dictionary<string, ServiceIdState>(StringComparer.Ordinal);

        var serviceIds = graph.Services.Select(static s => s.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var publication in graph.Publications)
        {
            if (!serviceIds.Contains(publication.ServiceId) || !IsActivePublication(publication))
            {
                continue;
            }

            if (!_servicesByResource.TryGetValue(publication.ResourceId, out var services))
            {
                services = new HashSet<string>(StringComparer.Ordinal);
                _servicesByResource[publication.ResourceId] = services;
            }

            services.Add(publication.ServiceId);
            if (!resourcesById.TryGetValue(publication.ResourceId, out var resource))
            {
                continue;
            }

            var state = GetOrCreateState(publication.ServiceId);
            foreach (var existing in resource.Relationships)
            {
                var id = GeoServicesRelationshipId.Effective(existing);
                state.UsedIds.Add(id);
                state.Register(BuildEntry(resource.Metadata.Id, existing), id);
            }
        }
    }

    internal int Allocate(RelationshipAllocationRequest allocation)
    {
        var services = CollectServices(allocation.OriginResourceId, allocation.RelatedResourceId);
        var entry = BuildEntry(allocation);
        var reciprocalId = FindReciprocalId(services, entry);
        if (reciprocalId.HasValue)
        {
            Record(services, entry, reciprocalId.Value);
            return reciprocalId.Value;
        }

        var usedIds = CollectUsedIds(services);
        var chosen = allocation.PreferredId >= 0 && !usedIds.Contains(allocation.PreferredId)
            ? allocation.PreferredId
            : Enumerable.Range(0, usedIds.Count + 1).First(id => !usedIds.Contains(id));
        Record(services, entry, chosen);
        return chosen;
    }

    internal bool IsIdUsedByAnotherClass(RelationshipAllocationRequest allocation, int candidateId)
    {
        var services = CollectServices(allocation.OriginResourceId, allocation.RelatedResourceId);
        var entry = BuildEntry(allocation);

        foreach (var serviceId in services)
        {
            if (_stateByService.TryGetValue(serviceId, out var state)
                && state.IsUsedByAnotherClass(entry.Key, candidateId))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsActivePublication(MetadataV2Layer publication)
        => publication.Status is null
           || publication.Status.Lifecycle is not (
               MetadataV2LifecycleStatus.Retired
               or MetadataV2LifecycleStatus.Archived);

    private HashSet<string> CollectServices(string originResourceId, string relatedResourceId)
    {
        var services = new HashSet<string>(StringComparer.Ordinal);
        if (_servicesByResource.TryGetValue(originResourceId, out var originServices))
        {
            services.UnionWith(originServices);
        }

        if (_servicesByResource.TryGetValue(relatedResourceId, out var relatedServices))
        {
            services.UnionWith(relatedServices);
        }

        return services;
    }

    private HashSet<int> CollectUsedIds(HashSet<string> services)
    {
        var used = new HashSet<int>();
        foreach (var serviceId in services)
        {
            if (_stateByService.TryGetValue(serviceId, out var state))
            {
                used.UnionWith(state.UsedIds);
            }
        }

        return used;
    }

    private int? FindReciprocalId(HashSet<string> services, RelationshipEntry entry)
    {
        int? matched = null;
        foreach (var serviceId in services)
        {
            if (!_stateByService.TryGetValue(serviceId, out var state)
                || state.FindReciprocalId(entry) is not { } reciprocalId)
            {
                continue;
            }

            if (matched.HasValue && matched.Value != reciprocalId)
            {
                return null;
            }

            matched = reciprocalId;
        }

        if (!matched.HasValue)
        {
            return null;
        }

        foreach (var serviceId in services)
        {
            if (_stateByService.TryGetValue(serviceId, out var state)
                && state.IsUsedByAnotherClass(entry.Key, matched.Value))
            {
                return null;
            }
        }

        return matched;
    }

    private void Record(HashSet<string> services, RelationshipEntry entry, int assignedId)
    {
        foreach (var serviceId in services)
        {
            var state = GetOrCreateState(serviceId);
            state.UsedIds.Add(assignedId);
            state.Register(entry, assignedId);
        }
    }

    private ServiceIdState GetOrCreateState(string serviceId)
    {
        if (!_stateByService.TryGetValue(serviceId, out var state))
        {
            state = new ServiceIdState();
            _stateByService[serviceId] = state;
        }

        return state;
    }

    private static RelationshipEntry BuildEntry(string localResourceId, MetadataV2Relationship relationship)
    {
        var side = ResolveSide(relationship.Role);
        var (originRes, destRes, originKey, destKey) = side == RelationshipSide.Destination
            ? (relationship.RelatedResourceId, localResourceId, relationship.DestinationField, relationship.OriginField)
            : (localResourceId, relationship.RelatedResourceId, relationship.OriginField, relationship.DestinationField);
        return new RelationshipEntry(
            new RelationshipClassKey
            {
                OriginResourceId = originRes,
                DestinationResourceId = destRes,
                OriginPrimaryKey = originKey.ToUpperInvariant(),
                OriginForeignKey = destKey.ToUpperInvariant(),
                Cardinality = relationship.Cardinality.ToUpperInvariant(),
                Kind = relationship.Composite ? RelationshipKind.Composite : RelationshipKind.Simple
            },
            side);
    }

    private static RelationshipEntry BuildEntry(RelationshipAllocationRequest allocation)
    {
        var side = ResolveSide(allocation.Role);
        var (originRes, destRes, originKey, destKey) = side == RelationshipSide.Destination
            ? (allocation.RelatedResourceId, allocation.OriginResourceId, allocation.DestinationKeyField, allocation.OriginKeyField)
            : (allocation.OriginResourceId, allocation.RelatedResourceId, allocation.OriginKeyField, allocation.DestinationKeyField);
        return new RelationshipEntry(
            new RelationshipClassKey
            {
                OriginResourceId = originRes,
                DestinationResourceId = destRes,
                OriginPrimaryKey = originKey.ToUpperInvariant(),
                OriginForeignKey = destKey.ToUpperInvariant(),
                Cardinality = allocation.CardinalityV2.ToUpperInvariant(),
                Kind = allocation.Composite ? RelationshipKind.Composite : RelationshipKind.Simple
            },
            side);
    }

    private static RelationshipSide ResolveSide(string? role)
        => role?.Trim() is { } value
           && (value.Equals("destination", StringComparison.OrdinalIgnoreCase)
               || value.Equals("esriRelRoleDestination", StringComparison.OrdinalIgnoreCase))
            ? RelationshipSide.Destination
            : RelationshipSide.Origin;

    internal sealed record RelationshipAllocationRequest
    {
        public required string OriginResourceId { get; init; }

        public required string RelatedResourceId { get; init; }

        public required string Role { get; init; }

        public required string OriginKeyField { get; init; }

        public required string DestinationKeyField { get; init; }

        public required string CardinalityV2 { get; init; }

        public required bool Composite { get; init; }

        public required int PreferredId { get; init; }
    }

    private enum RelationshipSide
    {
        Origin,
        Destination
    }

    private enum RelationshipKind
    {
        Simple,
        Composite
    }

    private readonly record struct RelationshipEntry(RelationshipClassKey Key, RelationshipSide Side);

    private sealed record RelationshipClassKey
    {
        public required string OriginResourceId { get; init; }

        public required string DestinationResourceId { get; init; }

        public required string OriginPrimaryKey { get; init; }

        public required string OriginForeignKey { get; init; }

        public required string Cardinality { get; init; }

        public required RelationshipKind Kind { get; init; }
    }

    private sealed class ServiceIdState
    {
        public HashSet<int> UsedIds { get; } = [];

        private readonly Dictionary<RelationshipClassKey, (RelationshipSide Side, int Id)> _byClass = new();
        private readonly Dictionary<int, HashSet<RelationshipClassKey>> _classesById = new();

        public void Register(RelationshipEntry entry, int id)
        {
            _byClass.TryAdd(entry.Key, (entry.Side, id));
            if (!_classesById.TryGetValue(id, out var classes))
            {
                classes = [];
                _classesById[id] = classes;
            }

            classes.Add(entry.Key);
        }

        public int? FindReciprocalId(RelationshipEntry entry)
            => _byClass.TryGetValue(entry.Key, out var existing) && existing.Side != entry.Side
                ? existing.Id
                : null;

        public bool IsUsedByAnotherClass(RelationshipClassKey key, int id)
            => _classesById.TryGetValue(id, out var classes)
               && classes.Any(other => other != key);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    internal static ServiceRelationshipInfo[] BuildServiceRelationshipResponseV2(
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        MetadataV2GraphSnapshot snapshot)
    {
        var relationships = ResolveServiceRelationships(publications, snapshot);

        // Resource-local identities cannot safely be remapped independently of
        // the layer metadata and related-records query contract.
        return relationships.Clashes is [var clash, ..]
            ? throw new InvalidOperationException($"Relationship class id {clash.Id} is ambiguous within the service.")
            : relationships.Classes;
    }

    // Destination-side metadata is reversed when the relationship class is described from the other resource.
    internal static ServiceRelationships ResolveServiceRelationships(
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        MetadataV2GraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(publications);
        ArgumentNullException.ThrowIfNull(snapshot);

        var visible = new Dictionary<string, (int LayerId, MetadataV2Object Resource)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (publication, resource) in publications
            .OrderByDescending(pair => pair.Publication.IsPrimary)
            .ThenBy(pair => pair.Publication.LayerIndex ?? snapshot.ResolveStorageLayerId(pair.Resource) ?? -1))
        {
            if (!snapshot.IsRoutable(publication))
            {
                continue;
            }

            var layerId = publication.LayerIndex ?? snapshot.ResolveStorageLayerId(resource) ?? -1;
            if (layerId >= 0)
            {
                visible.TryAdd(resource.Metadata.Id, (layerId, resource));
            }
        }

        var result = new Dictionary<int, ServiceRelationshipInfo>();
        var identities = new Dictionary<int, (ServiceRelationshipClassIdentity Class, bool DestinationSide)>();
        var reciprocals = new HashSet<int>();
        var clashes = new List<RelationshipIdClash>();
        // Prefer the origin declaration when reciprocal declarations have the same id.
        var declarations = visible.Values
            .SelectMany(local => local.Resource.Relationships.Select(relationship => (Local: local, Relationship: relationship)))
            .OrderBy(pair => IsDestinationRelationshipRole(pair.Relationship.Role))
            .ThenBy(pair => pair.Local.LayerId);
        foreach (var (local, relationship) in declarations)
        {
            if (!visible.TryGetValue(relationship.RelatedResourceId, out var related))
            {
                continue;
            }

            var role = MapEsriRelationshipRole(relationship.Role);
            if (role is not ("esriRelRoleOrigin" or "esriRelRoleDestination"))
            {
                // Other canonical vocabularies do not establish GSR origin/destination roles.
                continue;
            }

            var destinationSide = IsDestinationRelationshipRole(role);
            var origin = destinationSide ? related : local;
            var destination = destinationSide ? local : related;
            var id = EffectiveRelationshipId(relationship);
            var originPrimaryKey = destinationSide ? relationship.DestinationField : relationship.OriginField;
            var originForeignKey = destinationSide ? relationship.OriginField : relationship.DestinationField;
            var cardinality = MapEsriCardinality(relationship.Cardinality);
            var identity = new ServiceRelationshipClassIdentity(origin.Resource.Metadata.Id,
                destination.Resource.Metadata.Id, originPrimaryKey, originForeignKey,
                cardinality, relationship.Composite);
            if (identities.TryGetValue(id, out var existing))
            {
                if (existing.Class != identity || existing.DestinationSide == destinationSide || !reciprocals.Add(id))
                {
                    clashes.Add(new RelationshipIdClash(id, local.Resource.Metadata.Id, relationship.Id));
                    continue;
                }

                // Resource-local names describe traversal in each direction, not
                // the identity of the shared relationship class.
                result[id].BackwardPathLabel = relationship.Name;
                continue;
            }

            identities.Add(id, (identity, destinationSide));
            result.Add(id, new ServiceRelationshipInfo
            {
                Id = id,
                Name = relationship.Name,
                BackwardPathLabel = relationship.Name,
                ForwardPathLabel = relationship.Name,
                OriginLayerId = origin.LayerId,
                DestinationLayerId = destination.LayerId,
                OriginPrimaryKey = originPrimaryKey,
                OriginForeignKey = originForeignKey,
                DestinationPrimaryKey = destination.Resource.VisibleSchemaFields()
                    .FirstOrDefault(field => field.SemanticRoles.Any(semanticRole =>
                        semanticRole.Equals("id.primary", StringComparison.OrdinalIgnoreCase)))?.Name
                    ?? GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(destination.Resource),
                Cardinality = cardinality,
                Composite = relationship.Composite,
                Description = relationship.Description
            });
        }

        return new ServiceRelationships([.. result.Values.OrderBy(relationship => relationship.Id)], clashes);
    }

    // The id every GeoServices surface reports for a relationship: the configured one, or a stable hash of its string id.
    internal static int EffectiveRelationshipId(MetadataV2Relationship relationship)
        => relationship.GeoServicesRelationshipId ?? StableStringHash(relationship.Id);

    internal sealed record ServiceRelationships(ServiceRelationshipInfo[] Classes, IReadOnlyList<RelationshipIdClash> Clashes);

    // A declaration whose id already names a different relationship class of the same service.
    internal readonly record struct RelationshipIdClash(int Id, string ResourceId, string RelationshipId);

    private sealed record ServiceRelationshipClassIdentity(
        string OriginResourceId, string DestinationResourceId, string OriginPrimaryKey,
        string OriginForeignKey, string Cardinality, bool Composite);
}

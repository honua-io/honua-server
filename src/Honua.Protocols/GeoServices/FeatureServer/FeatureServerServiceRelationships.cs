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

    internal static ServiceRelationships ResolveServiceRelationships(
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        MetadataV2GraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(publications);
        ArgumentNullException.ThrowIfNull(snapshot);

        var classes = new Dictionary<int, ServiceRelationshipInfo>();
        var identities = new Dictionary<int, (ServiceRelationshipClassIdentity Class, bool DestinationSide)>();
        var reciprocals = new HashSet<int>();
        var clashes = new List<RelationshipIdClash>();
        foreach (var declaration in RelationshipDeclarations(VisibleResources(publications, snapshot)))
        {
            var id = EffectiveRelationshipId(declaration.Relationship);
            if (!identities.TryGetValue(id, out var existing))
            {
                identities.Add(id, (declaration.Class, declaration.DestinationSide));
                classes.Add(id, ToServiceRelationship(declaration));
            }
            else if (existing.Class == declaration.Class && existing.DestinationSide != declaration.DestinationSide && reciprocals.Add(id))
            {
                // Resource-local names describe traversal in each direction, not
                // the identity of the shared relationship class.
                classes[id].BackwardPathLabel = declaration.Relationship.Name;
            }
            else
            {
                clashes.Add(new RelationshipIdClash
                {
                    Id = id,
                    RelationshipId = declaration.Relationship.Id,
                    Class = declaration.Class,
                    EstablishedClass = existing.Class
                });
            }
        }

        return new ServiceRelationships([.. classes.Values.OrderBy(relationship => relationship.Id)], clashes);
    }

    private static Dictionary<string, VisibleResource> VisibleResources(
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        MetadataV2GraphSnapshot snapshot)
    {
        var visible = new Dictionary<string, VisibleResource>(StringComparer.OrdinalIgnoreCase);
        foreach (var (publication, resource) in publications
            .Where(pair => snapshot.IsRoutable(pair.Publication))
            .OrderByDescending(pair => pair.Publication.IsPrimary)
            .ThenBy(pair => pair.Publication.LayerIndex ?? snapshot.ResolveStorageLayerId(pair.Resource) ?? -1))
        {
            var layerId = publication.LayerIndex ?? snapshot.ResolveStorageLayerId(resource) ?? -1;
            if (layerId >= 0)
            {
                visible.TryAdd(resource.Metadata.Id, new VisibleResource(layerId, resource));
            }
        }

        return visible;
    }

    // The origin declaration comes first when reciprocal declarations have the same id.
    private static IEnumerable<RelationshipDeclaration> RelationshipDeclarations(Dictionary<string, VisibleResource> visible)
        => visible.Values
            .SelectMany(local => local.Resource.Relationships.Select(relationship => (Local: local, Relationship: relationship)))
            .OrderBy(pair => IsDestinationRelationshipRole(pair.Relationship.Role))
            .ThenBy(pair => pair.Local.LayerId)
            .Where(pair => visible.ContainsKey(pair.Relationship.RelatedResourceId)
                // Other canonical vocabularies do not establish GSR origin/destination roles.
                && MapEsriRelationshipRole(pair.Relationship.Role) is ("esriRelRoleOrigin" or "esriRelRoleDestination"))
            .Select(pair => ToDeclaration(pair.Local, visible[pair.Relationship.RelatedResourceId], pair.Relationship));

    // Destination-side metadata is reversed when the relationship class is described from the other resource.
    private static RelationshipDeclaration ToDeclaration(
        VisibleResource local, VisibleResource related, MetadataV2Relationship relationship)
    {
        var destinationSide = IsDestinationRelationshipRole(relationship.Role);
        var (origin, destination) = destinationSide ? (related, local) : (local, related);
        var (originPrimaryKey, originForeignKey) = destinationSide
            ? (relationship.DestinationField, relationship.OriginField)
            : (relationship.OriginField, relationship.DestinationField);
        return new RelationshipDeclaration
        {
            Relationship = relationship,
            Origin = origin,
            Destination = destination,
            DestinationSide = destinationSide,
            Class = new ServiceRelationshipClassIdentity(
                origin.Resource.Metadata.Id, destination.Resource.Metadata.Id, originPrimaryKey, originForeignKey,
                MapEsriCardinality(relationship.Cardinality), relationship.Composite)
        };
    }

    private static ServiceRelationshipInfo ToServiceRelationship(RelationshipDeclaration declaration) => new()
    {
        Id = EffectiveRelationshipId(declaration.Relationship),
        Name = declaration.Relationship.Name,
        BackwardPathLabel = declaration.Relationship.Name,
        ForwardPathLabel = declaration.Relationship.Name,
        OriginLayerId = declaration.Origin.LayerId,
        DestinationLayerId = declaration.Destination.LayerId,
        OriginPrimaryKey = declaration.Class.OriginPrimaryKey,
        OriginForeignKey = declaration.Class.OriginForeignKey,
        DestinationPrimaryKey = declaration.Destination.Resource.VisibleSchemaFields()
            .FirstOrDefault(field => field.SemanticRoles.Any(semanticRole =>
                semanticRole.Equals("id.primary", StringComparison.OrdinalIgnoreCase)))?.Name
            ?? GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(declaration.Destination.Resource),
        Cardinality = declaration.Class.Cardinality,
        Composite = declaration.Class.Composite,
        Description = declaration.Relationship.Description
    };

    // The id every GeoServices surface reports for a relationship: the configured one, or a stable hash of its string id.
    internal static int EffectiveRelationshipId(MetadataV2Relationship relationship)
        => relationship.GeoServicesRelationshipId ?? StableStringHash(relationship.Id);

    internal sealed record ServiceRelationships(ServiceRelationshipInfo[] Classes, IReadOnlyList<RelationshipIdClash> Clashes);

    // A declaration whose id already names a different relationship class of the same service.
    internal sealed record RelationshipIdClash
    {
        public required int Id { get; init; }

        public required string RelationshipId { get; init; }

        public required ServiceRelationshipClassIdentity Class { get; init; }

        public required ServiceRelationshipClassIdentity EstablishedClass { get; init; }
    }

    internal sealed record ServiceRelationshipClassIdentity(
        string OriginResourceId, string DestinationResourceId, string OriginPrimaryKey,
        string OriginForeignKey, string Cardinality, bool Composite);

    private readonly record struct VisibleResource(int LayerId, MetadataV2Object Resource);

    private sealed record RelationshipDeclaration
    {
        public required MetadataV2Relationship Relationship { get; init; }

        public required VisibleResource Origin { get; init; }

        public required VisibleResource Destination { get; init; }

        public required bool DestinationSide { get; init; }

        public required ServiceRelationshipClassIdentity Class { get; init; }
    }
}

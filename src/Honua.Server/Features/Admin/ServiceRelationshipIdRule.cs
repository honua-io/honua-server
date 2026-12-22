// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;

namespace Honua.Server.Features.Admin;

// GeoServices relationship ids are shared by all layers of a service.
internal static class ServiceRelationshipIdRule
{
    // Only clashes this change introduces are refused, so a service that already has one stays editable and repairable.
    internal static string? DescribeIntroducedClash(
        MetadataV2GraphSnapshot current, MetadataV2GraphSnapshot candidate, IReadOnlyCollection<string> changedResourceIds)
    {
        foreach (var service in candidate.Graph.Services)
        {
            var publications = ServicePublications(service, candidate);
            if (!publications.Any(pair => changedResourceIds.Contains(pair.Resource.Metadata.Id)))
            {
                continue;
            }

            var alreadyClashing = FeatureServerEndpoints.ResolveServiceRelationships(ServicePublications(service, current), current)
                .Clashes.SelectMany(ClashingClasses).ToHashSet();
            var introduced = FeatureServerEndpoints.ResolveServiceRelationships(publications, candidate)
                .Clashes.FirstOrDefault(clash => !alreadyClashing.IsSupersetOf(ClashingClasses(clash)));
            if (introduced is { } clash)
            {
                var usedIds = publications.SelectMany(pair => pair.Resource.Relationships)
                    .Select(FeatureServerEndpoints.EffectiveRelationshipId)
                    .ToHashSet();
                var freeId = Enumerable.Range(0, usedIds.Count + 1).First(id => !usedIds.Contains(id));
                return $"Relationship '{clash.RelationshipId}' resolves to esriRelationshipId {clash.Id}, which a different relationship in "
                    + $"service '{service.EffectivePublicName}' already uses. Relationship ids are shared by all layers of a service. "
                    + $"Set another esriRelationshipId; {freeId} is free.";
            }
        }

        return null;
    }

    private static IEnumerable<(int Id, FeatureServerEndpoints.ServiceRelationshipClassIdentity Class)> ClashingClasses(
        FeatureServerEndpoints.RelationshipIdClash clash)
        => [(clash.Id, clash.Class), (clash.Id, clash.EstablishedClass)];

    private static (MetadataV2Layer Publication, MetadataV2Object Resource)[] ServicePublications(
        MetadataV2Service service, MetadataV2GraphSnapshot snapshot)
        => [.. snapshot.Index.PublicationsByService[service.Metadata.Id]
            .Where(publication => snapshot.IsRoutable(publication)
                && ServiceProtocols.IsProtocolEnabled(service, publication, ServiceProtocols.FeatureServer))
            .Select(publication => (Publication: publication, Resource: snapshot.ResolveResource(publication)))
            .Where(pair => pair.Resource is not null)
            .Select(pair => (pair.Publication, pair.Resource!))];
}

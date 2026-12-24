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

            if (DescribeForService(service, publications, (current, candidate)) is { } message)
            {
                return message;
            }
        }

        return null;
    }

    internal static string? DescribeIntroducedProtocolClash(
        MetadataV2GraphSnapshot current, MetadataV2GraphSnapshot candidate, IReadOnlyCollection<string> serviceIds)
    {
        foreach (var service in candidate.Graph.Services.Where(s => serviceIds.Contains(s.Metadata.Id)))
        {
            var publications = ServicePublications(service, candidate);
            if (DescribeForService(service, publications, (current, candidate)) is { } message)
            {
                return message;
            }
        }

        return null;
    }

    private static string? DescribeForService(
        MetadataV2Service service,
        (MetadataV2Layer Publication, MetadataV2Object Resource)[] publications,
        (MetadataV2GraphSnapshot Current, MetadataV2GraphSnapshot Candidate) snapshots)
    {
        var currentService = snapshots.Current.Graph.Services
            .FirstOrDefault(existingService => string.Equals(existingService.Metadata.Id, service.Metadata.Id, StringComparison.Ordinal))
            ?? service;
        var existing = FeatureServerEndpoints.ResolveServiceRelationships(
            ServicePublications(currentService, snapshots.Current), snapshots.Current).Clashes;
        var clashes = FeatureServerEndpoints.ResolveServiceRelationships(publications, snapshots.Candidate).Clashes;
        var introduced = clashes.FirstOrDefault(clash => IsIntroduced(clash, clashes, existing));
        if (introduced is not { } clash)
        {
            return null;
        }

        // A disabled layer keeps its ids for when it is enabled again.
        var usedIds = snapshots.Candidate.Index.PublicationsByService[service.Metadata.Id]
            .Select(publication => snapshots.Candidate.ResolveResource(publication))
            .OfType<MetadataV2Object>()
            .SelectMany(static resource => resource.Relationships)
            .Select(FeatureServerEndpoints.EffectiveRelationshipId)
            .ToHashSet();
        var freeId = Enumerable.Range(0, usedIds.Count + 1).First(id => !usedIds.Contains(id));
        return $"Relationship '{clash.RelationshipId}' resolves to GeoServices relationship id {clash.Id}, which a different relationship in "
            + $"service '{service.EffectivePublicName}' already uses. These ids are shared by all layers of a service. "
            + $"Set another id; {freeId} is free.";
    }

    // Repairing one side of a clash can change which declarations are paired, so the relationships are compared, not the pairs.
    private static bool IsIntroduced(
        FeatureServerEndpoints.RelationshipIdClash clash,
        IReadOnlyList<FeatureServerEndpoints.RelationshipIdClash> clashes,
        IReadOnlyList<FeatureServerEndpoints.RelationshipIdClash> existing)
    {
        var existingWithId = existing.Where(other => other.Id == clash.Id).ToArray();
        var knownClasses = existingWithId.SelectMany(other => new[] { other.Class, other.EstablishedClass }).ToHashSet();
        return clashes.Count(other => other.Id == clash.Id) > existingWithId.Length
            || !knownClasses.IsSupersetOf([clash.Class, clash.EstablishedClass]);
    }

    private static (MetadataV2Layer Publication, MetadataV2Object Resource)[] ServicePublications(
        MetadataV2Service service, MetadataV2GraphSnapshot snapshot)
        => [.. snapshot.Index.PublicationsByService[service.Metadata.Id]
            .Where(publication => snapshot.IsRoutable(publication)
                && ServiceProtocols.IsProtocolEnabled(service, publication, ServiceProtocols.FeatureServer))
            .Select(publication => (Publication: publication, Resource: snapshot.ResolveResource(publication)))
            .Where(pair => pair.Resource is not null)
            .Select(pair => (pair.Publication, pair.Resource!))];
}

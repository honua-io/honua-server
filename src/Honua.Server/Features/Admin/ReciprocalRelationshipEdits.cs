// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

// Two layers that declare one relationship from both ends must agree on its keys, cardinality and composite flag,
// so an edit that names only one of the layers also updates the declaration on the other one.
internal static class ReciprocalRelationshipEdits
{
    internal static void UpdateOtherSides(MetadataV2GraphSnapshot current, Dictionary<string, MetadataV2Object> replacements)
    {
        var requested = replacements.Values.ToArray();
        var requestedIds = requested.Select(static resource => resource.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var resource in requested)
        {
            var before = current.Index.ResourcesById[resource.Metadata.Id];
            foreach (var edited in resource.Relationships.Where(item => !requestedIds.Contains(item.RelatedResourceId)))
            {
                if (before.Relationships.FirstOrDefault(previous => IsSameRelationship(previous, edited)) is not { } previous)
                {
                    continue;
                }

                var related = replacements.GetValueOrDefault(edited.RelatedResourceId)
                    ?? current.Index.ResourcesById[edited.RelatedResourceId];
                var declarations = related.Relationships
                    .Select(declaration => declaration.RelatedResourceId == resource.Metadata.Id && IsOtherSide(declaration, previous)
                        ? AgreeWith(declaration, edited)
                        : declaration)
                    .ToArray();
                if (!declarations.SequenceEqual(related.Relationships))
                {
                    replacements[related.Metadata.Id] = related with { Relationships = declarations };
                }
            }
        }
    }

    private static bool IsSameRelationship(MetadataV2Relationship previous, MetadataV2Relationship edited)
        => GeoServicesRelationshipId.Effective(previous) == GeoServicesRelationshipId.Effective(edited)
            && previous.RelatedResourceId == edited.RelatedResourceId
            && GeoServicesRelationshipRole.IsDestination(previous.Role) == GeoServicesRelationshipRole.IsDestination(edited.Role);

    private static bool IsOtherSide(MetadataV2Relationship declaration, MetadataV2Relationship previous)
        => GeoServicesRelationshipId.Effective(declaration) == GeoServicesRelationshipId.Effective(previous)
            && GeoServicesRelationshipRole.IsDestination(declaration.Role) != GeoServicesRelationshipRole.IsDestination(previous.Role)
            && string.Equals(declaration.OriginField, previous.DestinationField, StringComparison.OrdinalIgnoreCase)
            && string.Equals(declaration.DestinationField, previous.OriginField, StringComparison.OrdinalIgnoreCase)
            && string.Equals(declaration.Cardinality, previous.Cardinality, StringComparison.OrdinalIgnoreCase)
            && declaration.Composite == previous.Composite;

    private static MetadataV2Relationship AgreeWith(MetadataV2Relationship declaration, MetadataV2Relationship edited)
        => declaration with
        {
            OriginField = edited.DestinationField,
            DestinationField = edited.OriginField,
            Cardinality = edited.Cardinality,
            Composite = edited.Composite
        };
}

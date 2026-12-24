// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

// Two layers that declare one relationship from both ends must agree on its GeoServices id, keys, cardinality and composite
// flag, so an edit that names only one of the layers also updates the declaration on the other one.
internal static class ReciprocalRelationshipEdits
{
    private sealed record Edit(MetadataV2Relationship Previous, MetadataV2Relationship Edited);

    internal static void UpdateOtherSides(MetadataV2GraphSnapshot current, Dictionary<string, MetadataV2Object> replacements)
    {
        var requested = replacements.Values.ToArray();
        var requestedIds = requested.Select(static resource => resource.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var resource in requested)
        {
            var editsByRelatedResource = EditsOf(current.Index.ResourcesById[resource.Metadata.Id].Relationships, resource.Relationships)
                .Where(edit => !requestedIds.Contains(edit.Edited.RelatedResourceId))
                .GroupBy(static edit => edit.Edited.RelatedResourceId, StringComparer.Ordinal);
            foreach (var edits in editsByRelatedResource)
            {
                var related = replacements.GetValueOrDefault(edits.Key) ?? current.Index.ResourcesById[edits.Key];
                var reciprocal = related.Relationships
                    .Where(declaration => declaration.RelatedResourceId == resource.Metadata.Id)
                    .ToArray();
                var unambiguous = edits
                    .Where(edit => KeepsGeoServicesId(edit) || reciprocal.Count(declaration => IsOtherSide(declaration, edit.Previous)) == 1)
                    .ToArray();
                var declarations = related.Relationships
                    .Select(declaration => declaration.RelatedResourceId == resource.Metadata.Id
                        && unambiguous.FirstOrDefault(edit => IsOtherSide(declaration, edit.Previous)) is { } edit
                            ? AgreeWith(declaration, edit)
                            : declaration)
                    .ToArray();
                if (!declarations.SequenceEqual(related.Relationships))
                {
                    replacements[related.Metadata.Id] = related with { Relationships = declarations };
                }
            }
        }
    }

    private static IEnumerable<Edit> EditsOf(IReadOnlyList<MetadataV2Relationship> before, IReadOnlyList<MetadataV2Relationship> after)
    {
        var keptIds = after.Select(static relationship => relationship.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var edited in after)
        {
            var candidates = before.Where(previous => HasSameEnds(previous, edited)).ToArray();
            var previous = candidates.FirstOrDefault(candidate => candidate.Id == edited.Id)
                ?? candidates.FirstOrDefault(candidate => !keptIds.Contains(candidate.Id) && HasSameGeoServicesId(candidate, edited));
            if (previous is null)
            {
                continue;
            }

            var edit = new Edit(previous, edited);
            if (KeepsGeoServicesId(edit) || candidates.Count(candidate => HasSameGeoServicesId(candidate, previous)) == 1)
            {
                yield return edit;
            }
        }
    }

    // Declarations that share an id cannot be told apart, so a new id is carried over only when one declaration on each layer had the old one.
    private static bool KeepsGeoServicesId(Edit edit) => HasSameGeoServicesId(edit.Previous, edit.Edited);

    private static bool HasSameEnds(MetadataV2Relationship first, MetadataV2Relationship second)
        => first.RelatedResourceId == second.RelatedResourceId
            && GeoServicesRelationshipRole.IsDestination(first.Role) == GeoServicesRelationshipRole.IsDestination(second.Role);

    private static bool HasSameGeoServicesId(MetadataV2Relationship first, MetadataV2Relationship second)
        => GeoServicesRelationshipId.Effective(first) == GeoServicesRelationshipId.Effective(second);

    private static bool IsOtherSide(MetadataV2Relationship declaration, MetadataV2Relationship previous)
        => HasSameGeoServicesId(declaration, previous)
            && GeoServicesRelationshipRole.IsDestination(declaration.Role) != GeoServicesRelationshipRole.IsDestination(previous.Role)
            && string.Equals(declaration.OriginField, previous.DestinationField, StringComparison.OrdinalIgnoreCase)
            && string.Equals(declaration.DestinationField, previous.OriginField, StringComparison.OrdinalIgnoreCase)
            && string.Equals(declaration.Cardinality, previous.Cardinality, StringComparison.OrdinalIgnoreCase)
            && declaration.Composite == previous.Composite;

    private static MetadataV2Relationship AgreeWith(MetadataV2Relationship declaration, Edit edit)
    {
        var edited = edit.Edited;
        return declaration with
        {
            GeoServicesRelationshipId = KeepsGeoServicesId(edit)
                ? declaration.GeoServicesRelationshipId
                : GeoServicesRelationshipId.Effective(edited),
            OriginField = edited.DestinationField,
            DestinationField = edited.OriginField,
            Cardinality = edited.Cardinality,
            Composite = edited.Composite
        };
    }
}

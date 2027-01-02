// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.OData.Services;

internal readonly record struct ODataNavigation(MetadataV2Relationship Relationship, string Name);

// Names published in $metadata, payloads and context URLs. Every navigation property returns the one
// Feature entity type, so a name has to be unique only within the resource that declares it.
internal static class ODataNavigationNames
{
    public static ODataNavigation[] For(MetadataV2Object resource)
    {
        var usesByName = resource.Relationships
            .GroupBy(static relationship => ODataUtilityService.SanitizeIdentifier(relationship.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.OrdinalIgnoreCase);

        return [.. resource.Relationships.Select(relationship =>
        {
            var name = ODataUtilityService.SanitizeIdentifier(relationship.Name);
            return new ODataNavigation(relationship, usesByName[name] > 1 ? QualifiedName(relationship) : name);
        })];
    }

    public static string[] AcceptedNames(MetadataV2Relationship relationship)
        => [relationship.Name, ODataUtilityService.SanitizeIdentifier(relationship.Name), QualifiedName(relationship)];

    private static string QualifiedName(MetadataV2Relationship relationship)
        => ODataUtilityService.BuildRelationshipMetadataNameForV2(relationship.Name, relationship.Id);
}

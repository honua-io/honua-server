// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Domain.V2;

public static class GeoServicesRelationshipId
{
    public static int Effective(MetadataV2Relationship relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        return relationship.GeoServicesRelationshipId ?? StableHash(relationship.Id);
    }

    public static int StableHash(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        const uint OffsetBasis = 2166136261u;
        const uint Prime = 16777619u;
        var hash = OffsetBasis;
        foreach (var ch in value)
        {
            hash ^= ch;
            hash *= Prime;
        }

        return (int)(hash & 0x7FFFFFFFu);
    }
}

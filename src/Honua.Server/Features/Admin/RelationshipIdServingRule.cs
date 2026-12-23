// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

#if !HONUA_EXCLUDE_GEOSERVICES
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

internal sealed class RelationshipIdServingRule : ILayerServingRule
{
    public string? DescribeRefusal(MetadataV2GraphSnapshot current, MetadataV2GraphSnapshot candidate)
    {
        var servedBefore = current.Graph.Publications.Where(current.IsRoutable)
            .Select(static publication => publication.Metadata.Id)
            .ToHashSet(StringComparer.Ordinal);
        var servicesWithNewLayers = candidate.Graph.Publications
            .Where(publication => !servedBefore.Contains(publication.Metadata.Id) && candidate.IsRoutable(publication))
            .Select(static publication => publication.ServiceId)
            .ToHashSet(StringComparer.Ordinal);
        return ServiceRelationshipIdRule.DescribeIntroducedProtocolClash(current, candidate, servicesWithNewLayers);
    }
}
#endif

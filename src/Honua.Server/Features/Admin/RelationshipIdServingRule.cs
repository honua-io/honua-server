// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

#if !HONUA_EXCLUDE_GEOSERVICES
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

internal sealed class RelationshipIdServingRule : ILayerServingRule
{
    // The relationships of a disabled layer cannot be edited, so the repair is on the layers that are enabled.
    public string? DescribeRefusal(MetadataV2GraphSnapshot current, MetadataV2GraphSnapshot candidate)
    {
        var serviceIds = candidate.Graph.Services.Select(static service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        return ServiceRelationshipIdRule.DescribeIntroducedProtocolClash(current, candidate, serviceIds) is { } clash
            ? $"{clash} Change it on a layer that is enabled."
            : null;
    }
}
#endif

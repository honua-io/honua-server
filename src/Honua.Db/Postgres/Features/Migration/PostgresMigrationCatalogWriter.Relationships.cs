// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Abstractions;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class PostgresMigrationCatalogWriter
{
    private static bool RetainsCompositeOwnership(
        (MetadataV2Relationship Existing, MigrationRelationshipApplyRequest Request) pair,
        ServiceRelationshipIdAllocator.RelationshipAllocationRequest allocation,
        ServiceRelationshipIdAllocator idAllocator)
    {
        var (existing, request) = pair;
        if (!MatchesCompositeShape(existing, request))
        {
            return false;
        }

        return RetainsRequestedRelationshipId(existing, request, (allocation, idAllocator));
    }

    private static bool MatchesCompositeShape(MetadataV2Relationship existing, MigrationRelationshipApplyRequest request)
    {
        var role = NormalizeRelationshipRole(request.Role);
        if (!existing.Composite
            || !string.Equals(existing.RelatedResourceId, BuildResourceId(request.RelatedLayerId), StringComparison.Ordinal)
            || !string.Equals(existing.OriginField, request.OriginKeyField, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(existing.DestinationField, request.DestinationKeyField, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(NormalizeRelationshipRole(existing.Role), role, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(existing.Cardinality, MapCardinalityToV2(request.Cardinality), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(request.Name)
            || string.Equals(existing.Name, request.Name, StringComparison.Ordinal);
    }

    private static bool RetainsRequestedRelationshipId(
        MetadataV2Relationship existing,
        MigrationRelationshipApplyRequest request,
        (ServiceRelationshipIdAllocator.RelationshipAllocationRequest Allocation, ServiceRelationshipIdAllocator Allocator) ctx)
    {
        if (!request.GeoServicesRelationshipId.HasValue)
        {
            return true;
        }

        var requestedId = request.GeoServicesRelationshipId.Value;
        if (existing.GeoServicesRelationshipId is not { } existingId || existingId < 0)
        {
            return false;
        }

        if (ctx.Allocator.IsIdUsedByAnotherClass(ctx.Allocation, existingId))
        {
            return false;
        }

        // Accept a reallocated id only when the requested id is still held by another relationship.
        return existingId == requestedId
            || ctx.Allocator.IsIdUsedByAnotherClass(ctx.Allocation, requestedId)
            || ctx.Allocator.IsIdTakenOnSameSide(ctx.Allocation, requestedId);
    }
}

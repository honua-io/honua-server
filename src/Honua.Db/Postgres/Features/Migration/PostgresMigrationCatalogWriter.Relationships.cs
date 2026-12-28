// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class PostgresMigrationCatalogWriter
{
    private const string CompositeRelationshipConflictMessage =
        "The existing SQL relationship does not match the reviewed composite mapping. " +
        "Related layer, role, name, and join fields must agree before this mapping can be accepted.";

    internal enum ExistingRelationshipCheck
    {
        Absent,
        Matches,
        Conflicts,
    }

    internal readonly record struct CompositePrecheckContext
    {
        public required NpgsqlConnection Connection { get; init; }
        public required IMetadataV2GraphStore GraphStore { get; init; }
        public required List<MigrationRelationshipApplyRequest> CompositeRequests { get; init; }
        public required Dictionary<string, GraphRelationshipOutcome> GraphOutcomes { get; init; }
        public required List<MigrationRelationshipApplyRequest> V1Requests { get; init; }
        public required Dictionary<string, MigrationRelationshipApplyOutcome> Decisions { get; init; }
    }

    private async Task ApplyPrecheckedCompositeRelationshipsAsync(
        CompositePrecheckContext context,
        CancellationToken cancellationToken)
    {
        var (eligible, conflicting) = await FilterConflictingCompositeRequestsAsync(
            context.Connection, context.CompositeRequests, cancellationToken).ConfigureAwait(false);
        foreach (var conflict in conflicting)
        {
            context.Decisions[OutcomeKey(conflict)] = DeferredComposite(conflict, CompositeRelationshipConflictMessage);
        }

        if (eligible.Count == 0)
        {
            return;
        }

        var plan = await ApplyPlannedCompositeRelationshipsAsync(
            context.GraphStore, eligible, cancellationToken).ConfigureAwait(false);
        foreach (var decision in plan.Accepted)
        {
            var request = MatchCompositeRequest(eligible, decision);
            context.GraphOutcomes[OutcomeKey(request)] = new GraphRelationshipOutcome(decision.Outcome, decision.Message);
            context.V1Requests.Add(request);
        }

        foreach (var decision in plan.Rejected)
        {
            var request = MatchCompositeRequest(eligible, decision);
            context.Decisions[OutcomeKey(request)] = DeferredComposite(request, decision.Message);
        }
    }

    private static async Task<(List<MigrationRelationshipApplyRequest> Eligible, List<MigrationRelationshipApplyRequest> Conflicting)> FilterConflictingCompositeRequestsAsync(
        NpgsqlConnection connection,
        List<MigrationRelationshipApplyRequest> compositeRequests,
        CancellationToken cancellationToken)
    {
        var eligible = new List<MigrationRelationshipApplyRequest>(compositeRequests.Count);
        var conflicting = new List<MigrationRelationshipApplyRequest>();
        foreach (var request in compositeRequests)
        {
            var check = await InspectExistingRelationshipAsync(connection, request, cancellationToken).ConfigureAwait(false);
            if (check == ExistingRelationshipCheck.Conflicts)
            {
                conflicting.Add(request);
                continue;
            }

            eligible.Add(request);
        }

        return (eligible, conflicting);
    }

    internal static bool ExistingRelationshipRowMatches(
        (int RelatedLayerId, string Role, string OriginKey, string DestinationKey, string Name) existing,
        MigrationRelationshipApplyRequest request)
    {
        var relationshipId = ResolveRelationshipId(request);
        var expectedName = string.IsNullOrWhiteSpace(request.Name)
            ? $"rel-{relationshipId.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : request.Name!;
        return existing.RelatedLayerId == request.RelatedLayerId
            && string.Equals(NormalizeRelationshipRole(existing.Role),
                NormalizeRelationshipRole(request.Role), StringComparison.Ordinal)
            && string.Equals(existing.OriginKey, request.OriginKeyField, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.DestinationKey, request.DestinationKeyField, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Name, expectedName, StringComparison.Ordinal);
    }

    private static async Task<ExistingRelationshipCheck> InspectExistingRelationshipAsync(
        NpgsqlConnection connection,
        MigrationRelationshipApplyRequest request,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT related_layer_id, relationship_type, origin_foreign_key, destination_foreign_key, name
            FROM honua.relationships
            WHERE layer_id = @layerId AND relationship_id = @relationshipId;
            """;
        var relationshipId = ResolveRelationshipId(request);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@layerId", request.OriginLayerId);
        command.Parameters.AddWithValue("@relationshipId", relationshipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return ExistingRelationshipCheck.Absent;
        }

        var row = (reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
        return ExistingRelationshipRowMatches(row, request)
            ? ExistingRelationshipCheck.Matches
            : ExistingRelationshipCheck.Conflicts;
    }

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

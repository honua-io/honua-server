// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.SensorThings;

internal sealed partial class PostgresObservationStore
{
    private readonly record struct CollectionMutationContext
    {
        public required SensingTables Tables { get; init; }
        public required NpgsqlConnection Connection { get; init; }
        public required NpgsqlTransaction Transaction { get; init; }
        public required string Set { get; init; }
        public required long Id { get; init; }
        public int Depth { get; init; }
        public required DeepInsertBudget Budget { get; init; }
    }

    private readonly record struct EntitySetScope
    {
        public required SensingTables Tables { get; init; }
        public required NpgsqlConnection Connection { get; init; }
        public required NpgsqlTransaction Transaction { get; init; }
        public required string Set { get; init; }
    }

    private readonly record struct AssociationScope
    {
        public required NpgsqlConnection Connection { get; init; }
        public required NpgsqlTransaction Transaction { get; init; }
        public required string Table { get; init; }
        public required string OwnColumn { get; init; }
        public required string OtherColumn { get; init; }
        public required long OwnerId { get; init; }
    }

    private readonly record struct DeleteScope
    {
        public required SensingTables Tables { get; init; }
        public required NpgsqlConnection Connection { get; init; }
        public required NpgsqlTransaction Transaction { get; init; }
        public required string EntitySet { get; init; }
        public required long Id { get; init; }
    }

    private readonly record struct CollectionBinding(
        KeyValuePair<string, SensorThingsRelationship> Relation,
        JsonArray Array);

    private async Task ApplyInsertCollectionsAsync(CollectionMutationContext ctx, JsonObject body, CancellationToken ct)
    {
        foreach (var binding in EnumerateCollectionBindings(ctx.Set, body))
        {
            if (IsAssociationRelation(ctx.Set, binding.Relation.Key))
            {
                await AddAssociationLinksAsync(ctx, binding, ct).ConfigureAwait(false);
                continue;
            }

            await ApplyInverseCollectionAsync(ctx, binding, ct).ConfigureAwait(false);
        }
    }

    private async Task ApplyPatchCollectionsAsync(CollectionMutationContext ctx, JsonObject body, CancellationToken ct)
    {
        foreach (var binding in EnumerateCollectionBindings(ctx.Set, body))
        {
            if (ctx.Set == "Things" && binding.Relation.Key == "Locations")
            {
                await ReplaceThingLocationsAsync(ctx, binding.Array, ct).ConfigureAwait(false);
                continue;
            }

            if (ctx.Set == "HistoricalLocations" && binding.Relation.Key == "Locations")
            {
                await ReplaceHistoricalLocationsAsync(ctx, binding.Array, ct).ConfigureAwait(false);
                continue;
            }

            if (IsAssociationRelation(ctx.Set, binding.Relation.Key))
            {
                await AddAssociationLinksAsync(ctx, binding, ct).ConfigureAwait(false);
                continue;
            }

            await ApplyInverseCollectionAsync(ctx, binding, ct).ConfigureAwait(false);
        }
    }

    private static IEnumerable<CollectionBinding> EnumerateCollectionBindings(
        string set,
        JsonObject body)
    {
        foreach (var relation in SensorThingsRelationships.For(set).Where(r => r.Value.Many))
        {
            if (!body.TryGetPropertyValue(relation.Key, out var value)) continue;
            if (value is not JsonArray array) throw new SensorThingsValidationException($"{relation.Key} must be an array.");
            if (array.Count > 1000) throw new SensorThingsValidationException("Deep insert collection exceeds 1000 entities.");
            yield return new(relation, array);
        }
    }

    private static bool IsAssociationRelation(string set, string navigation) =>
        (set, navigation) is ("Things", "Locations")
            or ("Locations", "Things")
            or ("HistoricalLocations", "Locations")
            or ("Locations", "HistoricalLocations");

    private static AssociationScope BuildAssociationScope(CollectionMutationContext ctx, string navigation)
    {
        var history = ctx.Set == "HistoricalLocations" || navigation == "HistoricalLocations";
        var table = ctx.Tables.AssociationTable(history ? "sta_historical_location_location" : "sta_thing_location");
        var ownColumn = ctx.Set == "Locations" ? "location_id" : history ? "historical_location_id" : "thing_id";
        var otherColumn = ctx.Set == "Locations" ? history ? "historical_location_id" : "thing_id" : "location_id";
        return new()
        {
            Connection = ctx.Connection,
            Transaction = ctx.Transaction,
            Table = table,
            OwnColumn = ownColumn,
            OtherColumn = otherColumn,
            OwnerId = ctx.Id
        };
    }

    private async Task ReplaceThingLocationsAsync(CollectionMutationContext ctx, JsonArray array, CancellationToken ct)
    {
        // Per OGC STA 1.0 §10.3 / 1.1 §10.3, patching a Thing's Locations replaces its current
        // Location bindings and records a new HistoricalLocation whenever the set changed.
        await LockThingAsync(ctx.Tables, ctx.Connection, ctx.Transaction, ctx.Id, ct).ConfigureAwait(false);
        var desired = await ResolveTargetSetAsync(ctx, array, ct).ConfigureAwait(false);
        var scope = BuildAssociationScope(ctx, "Locations");
        var existing = await ReadAssociationTargetsAsync(scope, ct).ConfigureAwait(false);
        if (existing.SetEquals(desired)) return;

        await ReplaceAssociationLinksAsync(scope, desired, ct).ConfigureAwait(false);
        await ValidateCurrentLocationEncodingsAsync(ctx.Tables, ctx.Connection, ctx.Transaction, ctx.Id, ct).ConfigureAwait(false);
        await RecordHistoryAsync(ctx.Tables, ctx.Connection, ctx.Transaction, ctx.Id, ct).ConfigureAwait(false);
    }

    private async Task ReplaceHistoricalLocationsAsync(CollectionMutationContext ctx, JsonArray array, CancellationToken ct)
    {
        if (array.Count == 0)
            throw new SensorThingsValidationException("HistoricalLocation requires at least one Location.");
        var desired = await ResolveTargetSetAsync(ctx, array, ct).ConfigureAwait(false);
        var scope = BuildAssociationScope(ctx, "Locations");
        await ReplaceAssociationLinksAsync(scope, desired, ct).ConfigureAwait(false);
    }

    private async Task<HashSet<long>> ResolveTargetSetAsync(CollectionMutationContext ctx, JsonArray array, CancellationToken ct)
    {
        var desired = new HashSet<long>(array.Count);
        foreach (var item in array)
        {
            if (IsEntityIdReferenceNode(item))
            {
                ctx.Budget.Charge();
            }

            desired.Add(await ResolveEntityAsync(ctx.Tables, ctx.Connection, ctx.Transaction, "Locations", item, ctx.Depth, ctx.Budget, ct).ConfigureAwait(false));
        }

        return desired;
    }

    private static bool IsEntityIdReferenceNode(JsonNode? node)
        => node is JsonObject obj && obj.Count == 1 && obj["@iot.id"] is not null;

    // Clients link a fetched entity by sending it back whole. An unknown id with other members is only the
    // computed property of a deep insert, which OGC 18-088 10.2.1.2 tells the service to ignore.
    private static async Task<long?> FindLinkedEntityAsync(EntitySetScope scope, JsonNode? item, CancellationToken ct)
    {
        if (item is not JsonObject body || body["@iot.id"] is not { } key) return null;
        var id = RequirePositiveEntityId(key);
        if (await ExistsAsync(scope.Connection, scope.Transaction, scope.Tables.EntityTable(scope.Set), id, ct).ConfigureAwait(false)) return id;
        return IsEntityIdReferenceNode(body)
            ? throw new SensorThingsValidationException($"Referenced {scope.Set}({id}) does not exist.")
            : null;
    }

    private static EntitySetScope TargetScope(CollectionMutationContext ctx, CollectionBinding binding) => new()
    {
        Tables = ctx.Tables,
        Connection = ctx.Connection,
        Transaction = ctx.Transaction,
        Set = binding.Relation.Value.Target
    };

    private async Task AddAssociationLinksAsync(
        CollectionMutationContext ctx,
        CollectionBinding binding,
        CancellationToken ct)
    {
        var history = ctx.Set == "HistoricalLocations" || binding.Relation.Key == "HistoricalLocations";
        var scope = BuildAssociationScope(ctx, binding.Relation.Key);
        if (!history && ctx.Set == "Things")
        {
            await LockThingAsync(ctx.Tables, ctx.Connection, ctx.Transaction, ctx.Id, ct).ConfigureAwait(false);
        }

        var changed = false;
        foreach (var item in binding.Array)
        {
            if (IsEntityIdReferenceNode(item))
            {
                ctx.Budget.Charge();
            }

            var existed = await FindLinkedEntityAsync(TargetScope(ctx, binding), item, ct).ConfigureAwait(false) is not null;
            var related = await ResolveEntityAsync(ctx.Tables, ctx.Connection, ctx.Transaction, binding.Relation.Value.Target, item, ctx.Depth, ctx.Budget, ct).ConfigureAwait(false);
            changed |= await LinkAssociatedEntityAsync(ctx, (scope, related, history, existed), ct).ConfigureAwait(false);
        }

        if (!history && ctx.Set == "Things")
        {
            await ValidateCurrentLocationEncodingsAsync(ctx.Tables, ctx.Connection, ctx.Transaction, ctx.Id, ct).ConfigureAwait(false);
            if (changed)
            {
                await RecordHistoryAsync(ctx.Tables, ctx.Connection, ctx.Transaction, ctx.Id, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> LinkAssociatedEntityAsync(
        CollectionMutationContext ctx,
        (AssociationScope Scope, long RelatedId, bool IsHistory, bool RelatedExisted) link,
        CancellationToken ct)
    {
        if (!link.IsHistory && ctx.Set == "Locations")
        {
            await LockThingAsync(ctx.Tables, ctx.Connection, ctx.Transaction, link.RelatedId, ct).ConfigureAwait(false);
        }

        var added = await InsertAssociationLinkAsync(link.Scope, link.RelatedId, ct).ConfigureAwait(false);
        if (ctx.Set != "Locations") return added;

        if (!link.IsHistory && added && link.RelatedExisted)
        {
            await MoveThingAsync(ctx, link.RelatedId, ct).ConfigureAwait(false);
        }
        else if (!link.IsHistory)
        {
            await ValidateCurrentLocationEncodingsAsync(ctx.Tables, ctx.Connection, ctx.Transaction, link.RelatedId, ct).ConfigureAwait(false);
            if (added)
            {
                await RecordHistoryAsync(ctx.Tables, ctx.Connection, ctx.Transaction, link.RelatedId, ct).ConfigureAwait(false);
            }
        }
        else if (added)
        {
            await SynchronizeCurrentLocationAsync(ctx.Tables, ctx.Connection, ctx.Transaction, link.RelatedId, ct).ConfigureAwait(false);
        }

        return added;
    }

    // Locations that one request gives a Thing are representations of one place, so they stay together and need
    // distinct encodings (OGC 18-088 8.2.1, Table 4).
    private static async Task MoveThingAsync(CollectionMutationContext location, long thing, CancellationToken ct)
    {
        var isSamePlace = location.Budget.MovesByThing.TryGetValue(thing, out var move);
        if (!isSamePlace) await UnlinkEarlierLocationsAsync(location, thing, ct).ConfigureAwait(false);
        await ValidateCurrentLocationEncodingsAsync(location.Tables, location.Connection, location.Transaction, thing, ct).ConfigureAwait(false);
        if (isSamePlace)
        {
            await InsertAssociationLinkAsync(BuildAssociationScope(location, "HistoricalLocations"), move, ct).ConfigureAwait(false);
        }
        else if (await RecordHistoryAsync(location.Tables, location.Connection, location.Transaction, thing, ct).ConfigureAwait(false) is { } recorded)
        {
            location.Budget.MovesByThing.Add(thing, recorded);
        }
    }

    // OGC 18-088 8.2.2: a Thing's Location is its last known one. The earlier ones stay in its history.
    private static async Task UnlinkEarlierLocationsAsync(CollectionMutationContext location, long thing, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"DELETE FROM {location.Tables.AssociationTable("sta_thing_location")} WHERE thing_id=@thing AND location_id<>@location", location.Connection, location.Transaction);
        command.Parameters.AddWithValue("thing", thing);
        command.Parameters.AddWithValue("location", location.Id);
        await ExecuteCatalogNonQueryAsync(command, ct).ConfigureAwait(false);
    }

    private async Task ApplyInverseCollectionAsync(
        CollectionMutationContext ctx,
        CollectionBinding binding,
        CancellationToken ct)
    {
        var inverse = InverseNavigationName(ctx.Set, binding.Relation.Key);
        foreach (var item in binding.Array)
        {
            if (item is not JsonObject child) throw new SensorThingsValidationException("Related entities must be objects.");
            if (await FindLinkedEntityAsync(TargetScope(ctx, binding), child, ct).ConfigureAwait(false) is { } linked)
            {
                ctx.Budget.Charge();
                await ReparentRelatedEntityAsync(ctx, (binding.Relation.Value.Target, inverse, linked), ct).ConfigureAwait(false);
            }
            else
            {
                var nested = child.DeepClone().AsObject();
                nested[inverse] = new JsonObject { ["@iot.id"] = ctx.Id };
                await InsertEntityAsync(ctx.Tables, ctx.Connection, ctx.Transaction, binding.Relation.Value.Target, nested, ctx.Depth + 1, ctx.Budget, ct).ConfigureAwait(false);
            }
        }
    }

    private static string InverseNavigationName(string set, string navigation) => (set, navigation) switch
    {
        ("Things", "Datastreams") => "Thing",
        ("Sensors", "Datastreams") => "Sensor",
        ("ObservedProperties", "Datastreams") => "ObservedProperty",
        ("Things", "HistoricalLocations") => "Thing",
        ("Datastreams", "Observations") => "Datastream",
        ("FeaturesOfInterest", "Observations") => "FeatureOfInterest",
        _ => throw new SensorThingsValidationException("Unknown collection relationship.")
    };

    private static async Task ReparentRelatedEntityAsync(
        CollectionMutationContext ctx,
        (string Target, string Inverse, long RelatedId) binding,
        CancellationToken ct)
    {
        var column = ForeignKeys(binding.Target).Single(f => f.Navigation == binding.Inverse).Column;
        if (binding.Target == "Observations" && binding.Inverse == "Datastream")
        {
            await using var resultCommand = new NpgsqlCommand($"SELECT result_json::text FROM {ctx.Tables.EntityTable("Observations")} WHERE id=@related FOR UPDATE", ctx.Connection, ctx.Transaction);
            resultCommand.Parameters.AddWithValue("related", binding.RelatedId);
            var result = (string?)await ExecuteCatalogScalarAsync(resultCommand, ct).ConfigureAwait(false);
            await ValidateObservationTypeAsync(ctx.Tables, ctx.Connection, ctx.Transaction, new JsonObject { ["result"] = JsonNode.Parse(result ?? "null") }, ctx.Id, ct).ConfigureAwait(false);
        }

        var referenceAssignment = binding.Target == "Observations"
            ? "," + (binding.Inverse == "Datastream" ? "datastream_reference_id" : "feature_of_interest_reference_id") + "=@id"
            : string.Empty;
        await using var update = new NpgsqlCommand($"UPDATE {ctx.Tables.EntityTable(binding.Target)} SET {column}=@id{referenceAssignment} WHERE id=@related", ctx.Connection, ctx.Transaction);
        update.Parameters.AddWithValue("id", ctx.Id);
        update.Parameters.AddWithValue("related", binding.RelatedId);
        await ExecuteCatalogNonQueryAsync(update, ct).ConfigureAwait(false);
    }

    private static async Task<HashSet<long>> ReadAssociationTargetsAsync(AssociationScope scope, CancellationToken ct)
    {
        var existing = new HashSet<long>();
        await using var command = new NpgsqlCommand($"SELECT {scope.OtherColumn} FROM {scope.Table} WHERE {scope.OwnColumn}=@id", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", scope.OwnerId);
        await using var reader = await ExecuteCatalogReaderAsync(command, ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) existing.Add(reader.GetInt64(0));
        return existing;
    }

    private static async Task ReplaceAssociationLinksAsync(AssociationScope scope, IEnumerable<long> targets, CancellationToken ct)
    {
        await using (var clear = new NpgsqlCommand($"DELETE FROM {scope.Table} WHERE {scope.OwnColumn}=@id", scope.Connection, scope.Transaction))
        {
            clear.Parameters.AddWithValue("id", scope.OwnerId);
            await ExecuteCatalogNonQueryAsync(clear, ct).ConfigureAwait(false);
        }

        foreach (var related in targets)
        {
            await InsertAssociationLinkAsync(scope, related, ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> InsertAssociationLinkAsync(AssociationScope scope, long related, CancellationToken ct)
    {
        await using var link = new NpgsqlCommand($"INSERT INTO {scope.Table} ({scope.OwnColumn},{scope.OtherColumn}) VALUES (@id,@related) ON CONFLICT DO NOTHING", scope.Connection, scope.Transaction);
        link.Parameters.AddWithValue("id", scope.OwnerId);
        link.Parameters.AddWithValue("related", related);
        return await ExecuteCatalogNonQueryAsync(link, ct).ConfigureAwait(false) > 0;
    }

    // Per OGC STA 1.0 §10.4 (Table 23) and 1.1 §10.4, deleting a Thing, Sensor,
    // ObservedProperty, Datastream, or FeatureOfInterest cascades to its dependent
    // Datastreams and/or Observations within the same transaction.
    private static async Task CascadeDeleteDependentsAsync(DeleteScope scope, CancellationToken ct)
    {
        if (ReferencedDatastreamColumn(scope.EntitySet) is { } referenceColumn)
        {
            await ExecuteDeleteByIdAsync(scope, $"DELETE FROM {scope.Tables.EntityTable("Observations")} WHERE datastream_id IN (SELECT id FROM {scope.Tables.EntityTable("Datastreams")} WHERE {referenceColumn}=@id)", ct).ConfigureAwait(false);
            await ExecuteDeleteByIdAsync(scope, $"DELETE FROM {scope.Tables.EntityTable("Datastreams")} WHERE {referenceColumn}=@id", ct).ConfigureAwait(false);
            return;
        }

        if (scope.EntitySet == "Datastreams")
        {
            await ExecuteDeleteByIdAsync(scope, $"DELETE FROM {scope.Tables.EntityTable("Observations")} WHERE datastream_id=@id", ct).ConfigureAwait(false);
        }
        else if (scope.EntitySet == "FeaturesOfInterest")
        {
            await ExecuteDeleteByIdAsync(scope, $"DELETE FROM {scope.Tables.EntityTable("Observations")} WHERE feature_of_interest_id=@id", ct).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteDeleteByIdAsync(DeleteScope scope, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", scope.Id);
        await ExecuteCatalogNonQueryAsync(command, ct).ConfigureAwait(false);
    }

    private static string? ReferencedDatastreamColumn(string entitySet) => entitySet switch
    {
        "Things" => "thing_id",
        "Sensors" => "sensor_id",
        "ObservedProperties" => "observed_property_id",
        _ => null
    };
}

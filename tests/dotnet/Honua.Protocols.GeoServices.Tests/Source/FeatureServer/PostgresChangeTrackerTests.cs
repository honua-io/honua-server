// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.TestQuality)]
[Collection("Database")]
public sealed class PostgresChangeTrackerTests : IClassFixture<WebAppFixture>
{
    private static readonly long[] PreImageWindowIds = [1L, 2L, 3L, 4L];
    private readonly WebAppFixture _fixture;

    public PostgresChangeTrackerTests(WebAppFixture fixture)
    {
        _fixture = fixture;
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task ReplicaUpload_BatchWithoutOutbox_StampsEveryRowAndRestoresOrigin()
    {
        var schemaContext = (Honua.Infrastructure.Middleware.SchemaContext)_fixture
            .GetService<Honua.Core.Features.Infrastructure.Abstractions.ISchemaContext>();
        var previousSchema = schemaContext.CurrentSchema;
        schemaContext.CurrentSchema = _fixture.CurrentSchema;
        try
        {
            var writer = _fixture.GetService<IFeatureWriter>();
            var reader = _fixture.GetService<IFeatureReader>();
            var tracker = _fixture.GetService<IChangeTracker>();
            var baseline = await tracker.GetCurrentGenerationAsync();
            Honua.Core.Features.Infrastructure.Events.Outbox.FeatureMutationOutboxScope.Current.Should().BeNull();
            static Feature MakeFeature(string name, double x, double y) => Feature.Create(0,
                new NetTopologySuite.IO.WKBWriter().Write(new NetTopologySuite.Geometries.Point(x, y) { SRID = 4326 }),
                System.Collections.Immutable.ImmutableDictionary<string, object?>.Empty.Add("name", name));

            FeatureEditResult uploaded;
            using (ReplicaUploadOriginScope.Begin("bulk-replica"))
            {
                uploaded = await writer.ApplyEditsAsync(0, new FeatureEditBatch
                {
                    Creates = [MakeFeature("bulk-one", 10, 20), MakeFeature("bulk-two", 30, 40)],
                    RollbackOnFailure = false
                });
            }
            uploaded.CreatedCount.Should().Be(2, string.Join("; ", uploaded.CreateResults.Select(result => result.ErrorMessage)));
            uploaded.CreatedIds.Should().OnlyHaveUniqueItems();
            ReplicaUploadOriginScope.Current.Should().BeNull();
            var foreign = await writer.ApplyEditsAsync(0, new FeatureEditBatch
            {
                Creates = [MakeFeature("foreign-after-bulk", 50, 60)],
                RollbackOnFailure = false
            });
            foreign.CreatedCount.Should().Be(1);
            var ownDelta = await tracker.GetChangesSinceAsync(baseline, [0], null, "bulk-replica");
            ownDelta.Should().ContainSingle().Which.ObjectId.Should().Be(foreign.CreatedIds.Single());
            ownDelta.Single().OriginReplicaId.Should().BeNull();
            var otherDelta = await tracker.GetChangesSinceAsync(baseline, [0], null, "other-replica");
            otherDelta.Where(change => change.OriginReplicaId == "bulk-replica")
                .Select(change => change.ObjectId).Should().BeEquivalentTo(uploaded.CreatedIds);
            for (var index = 0; index < 2; index++)
            {
                var stored = await reader.GetAsync(0, uploaded.CreatedIds[index]);
                if (stored is not { } feature)
                {
                    throw new InvalidOperationException("stored feature was null");
                }

                feature.Attributes["name"].Should().Be(index == 0 ? "bulk-one" : "bulk-two");
                var geometryBytes = feature.Geometry ?? throw new InvalidOperationException("stored geometry was null");
                var geometry = new NetTopologySuite.IO.WKBReader().Read(geometryBytes);
                geometry.Coordinate.X.Should().Be(index == 0 ? 10 : 30);
                geometry.Coordinate.Y.Should().Be(index == 0 ? 20 : 40);
            }
        }
        finally
        {
            schemaContext.CurrentSchema = previousSchema;
        }
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task ReplicaOrigins_CollapseForeignHistory_AndRemainVisibleToOtherReplicas()
    {
        const int layerId = 990112;
        var tracker = _fixture.GetService<IChangeTracker>();
        var baseline = await tracker.GetCurrentGenerationAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        // These independently specified histories model A's two inserts, a later foreign update,
        // an ordinary foreign insert, and B's insert. Transaction-local origins must not leak.
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var command = new Npgsql.NpgsqlCommand("""
                SELECT set_config('honua.origin_replica_id', 'replica-A', true);
                INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
                VALUES (nextval('honua.sync_generation'), 990112, 8101, 1),
                       (nextval('honua.sync_generation'), 990112, 8102, 1);
                """, connection, transaction);
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }
        await using (var command = new Npgsql.NpgsqlCommand("""
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
            VALUES (nextval('honua.sync_generation'), 990112, 8101, 2),
                   (nextval('honua.sync_generation'), 990112, 8103, 1);
            """, connection))
        {
            await command.ExecuteNonQueryAsync();
        }
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var command = new Npgsql.NpgsqlCommand("""
                SELECT set_config('honua.origin_replica_id', 'replica-B', true);
                INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
                VALUES (nextval('honua.sync_generation'), 990112, 8104, 1);
                """, connection, transaction);
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        // A later partial update by A must not erase the preceding foreign update from its feed.
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var command = new Npgsql.NpgsqlCommand("""
                SELECT set_config('honua.origin_replica_id', 'replica-A', true);
                INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
                VALUES (nextval('honua.sync_generation'), 990112, 8101, 2);
                """, connection, transaction);
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        var forA = await tracker.GetChangesSinceAsync(baseline, [layerId], null, "replica-A");
        forA.Select(change => (change.ObjectId, change.Operation)).Should().BeEquivalentTo(new[]
        {
            (8101L, FeatureChangeOperation.Update),
            (8103L, FeatureChangeOperation.Insert),
            (8104L, FeatureChangeOperation.Insert)
        });
        forA.Single(change => change.ObjectId == 8101).OriginReplicaId.Should().BeNull();
        forA.Single(change => change.ObjectId == 8103).OriginReplicaId.Should().BeNull();
        forA.Single(change => change.ObjectId == 8104).OriginReplicaId.Should().Be("replica-B");

        var forB = await tracker.GetChangesSinceAsync(baseline, [layerId], null, "replica-B");
        forB.Select(change => (change.ObjectId, change.Operation)).Should().BeEquivalentTo(new[]
        {
            (8101L, FeatureChangeOperation.Insert),
            (8102L, FeatureChangeOperation.Insert),
            (8103L, FeatureChangeOperation.Insert)
        });
        forB.Single(change => change.ObjectId == 8102).OriginReplicaId.Should().Be("replica-A");
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesInWindow_WithAPageLimit_ReadsOnlyTheOldestChanges()
    {
        const int layerId = 990137;
        var tracker = _fixture.GetService<IChangeTracker>();
        var baseline = await tracker.GetCurrentGenerationAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var insert = new Npgsql.NpgsqlCommand("""
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
            SELECT nextval('honua.sync_generation'), 990137, objectid, 1
            FROM generate_series(9201, 9205) AS objectid
            ORDER BY objectid;
            """, connection);
        await insert.ExecuteNonQueryAsync();
        var through = await tracker.GetCurrentGenerationAsync();

        var page = await tracker.GetChangesInWindowAsync(new FeatureChangeWindow
        {
            SinceGeneration = baseline,
            ThroughGeneration = through,
            LayerIds = [layerId],
            Limit = 2
        });
        var whole = await tracker.GetChangesInWindowAsync(baseline, through, [layerId], null);

        page.Select(change => change.ObjectId).Should().Equal(9201L, 9202L);
        whole.Should().HaveCount(5);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesInWindow_WithKeysetCursorOnSharedGeneration_PagesWithoutGapsOrDuplicates()
    {
        const int layerId = 990138;
        var tracker = _fixture.GetService<IChangeTracker>();
        var baseline = await tracker.GetCurrentGenerationAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var sharedGenCmd = new Npgsql.NpgsqlCommand(
            "SELECT nextval('honua.sync_generation');", connection);
        var sharedGen = (long)(await sharedGenCmd.ExecuteScalarAsync())!;
        await using var insert = new Npgsql.NpgsqlCommand("""
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
            SELECT $1, 990138, objectid, 1
            FROM generate_series(9301, 9304) AS objectid
            ORDER BY objectid DESC;
            """, connection);
        insert.Parameters.AddWithValue(sharedGen);
        await insert.ExecuteNonQueryAsync();
        var through = await tracker.GetCurrentGenerationAsync();

        var page1 = await tracker.GetChangesInWindowAsync(new FeatureChangeWindow
        {
            SinceGeneration = baseline,
            ThroughGeneration = through,
            LayerIds = [layerId],
            Limit = 2
        });
        var last = page1[^1];
        var page2 = await tracker.GetChangesInWindowAsync(new FeatureChangeWindow
        {
            SinceGeneration = Math.Max(baseline, last.Generation - 1),
            ThroughGeneration = through,
            LayerIds = [layerId],
            Limit = 2,
            AfterGeneration = last.Generation,
            AfterObjectId = last.ObjectId
        });

        page1.Select(change => change.ObjectId).Should().Equal(9301L, 9302L);
        page2.Select(change => change.ObjectId).Should().Equal(9303L, 9304L);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesSince_FreshlyLoadedLayerWithoutObjectIds_CollapsesInSingleScan()
    {
        const int layerId = 990139;
        var tracker = _fixture.GetService<IChangeTracker>();
        var baseline = await tracker.GetCurrentGenerationAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var insert = new Npgsql.NpgsqlCommand("""
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
            SELECT nextval('honua.sync_generation'), 990139, objectid, 1
            FROM generate_series(1, 2600) AS objectid;
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
            VALUES (nextval('honua.sync_generation'), 990139, 1, 2),
                   (nextval('honua.sync_generation'), 990139, 2, 3),
                   (nextval('honua.sync_generation'), 990139, 3000, 2),
                   (nextval('honua.sync_generation'), 990139, 3000, 3);
            """, connection);
        await insert.ExecuteNonQueryAsync();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var changes = await tracker.GetChangesSinceAsync(baseline, [layerId], objectIds: null);
        stopwatch.Stop();

        changes.Should().HaveCount(2600);
        changes.Single(change => change.ObjectId == 1).Operation.Should().Be(FeatureChangeOperation.Insert);
        changes.Should().NotContain(change => change.ObjectId == 2);
        changes.Single(change => change.ObjectId == 3000).Operation.Should().Be(FeatureChangeOperation.Delete);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesInWindow_WhenSameFeatureChangesLater_CollapsesOnlyInsideTheWindow()
    {
        const int layerId = 990136;
        var tracker = _fixture.GetService<IChangeTracker>();
        var baseline = await tracker.GetCurrentGenerationAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var insert = new Npgsql.NpgsqlCommand("""
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
            VALUES (nextval('honua.sync_generation'), 990136, 9101, 1)
            RETURNING generation;
            """, connection);
        var throughGeneration = (long)(await insert.ExecuteScalarAsync())!;
        await using var update = new Npgsql.NpgsqlCommand("""
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation)
            VALUES (nextval('honua.sync_generation'), 990136, 9101, 2)
            RETURNING generation;
            """, connection);
        var laterGeneration = (long)(await update.ExecuteScalarAsync())!;

        // Filtering a feed after collapse would discard the insert because the later update
        // replaces it. The upper bound must apply before collapsing the feature's history.
        var firstWindow = await tracker.GetChangesInWindowAsync(baseline, throughGeneration, [layerId], null);
        var first = firstWindow.Should().ContainSingle().Which;
        first.ObjectId.Should().Be(9101);
        first.Generation.Should().Be(throughGeneration);
        first.Operation.Should().Be(FeatureChangeOperation.Insert);

        var nextWindow = await tracker.GetChangesInWindowAsync(throughGeneration, laterGeneration, [layerId], null);
        var next = nextWindow.Should().ContainSingle().Which;
        next.ObjectId.Should().Be(9101);
        next.Generation.Should().Be(laterGeneration);
        next.Operation.Should().Be(FeatureChangeOperation.Update);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetCurrentGeneration_ReturnsNonNegativeValue()
    {
        var tracker = _fixture.GetService<IChangeTracker>();
        var gen = await tracker.GetCurrentGenerationAsync();

        gen.Should().BeGreaterThanOrEqualTo(0);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetLayerGeneration_AfterAnEditToOneLayer_AdvancesOnlyThatLayer()
    {
        var schemaContext = (Honua.Infrastructure.Middleware.SchemaContext)_fixture
            .GetService<Honua.Core.Features.Infrastructure.Abstractions.ISchemaContext>();
        var previousSchema = schemaContext.CurrentSchema;
        schemaContext.CurrentSchema = _fixture.CurrentSchema;
        try
        {
            var tracker = _fixture.GetService<IChangeTracker>();
            var editedBefore = await tracker.GetLayerGenerationAsync(0);
            var untouchedBefore = await tracker.GetLayerGenerationAsync(99999);

            var created = await _fixture.GetService<IFeatureWriter>().ApplyEditsAsync(0, new FeatureEditBatch
            {
                Creates =
                [
                    Feature.Create(0,
                        new NetTopologySuite.IO.WKBWriter().Write(new NetTopologySuite.Geometries.Point(-157.8, 21.3) { SRID = 4326 }),
                        System.Collections.Immutable.ImmutableDictionary<string, object?>.Empty.Add("name", "layer-generation")),
                ],
                RollbackOnFailure = false
            });

            created.CreatedCount.Should().Be(1);
            (await tracker.GetLayerGenerationAsync(0)).Should().BeGreaterThan(editedBefore!.Value);
            (await tracker.GetLayerGenerationAsync(99999)).Should().Be(untouchedBefore);
        }
        finally
        {
            schemaContext.CurrentSchema = previousSchema;
        }
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesSince_EmptyLayerIds_ReturnsEmpty()
    {
        var tracker = _fixture.GetService<IChangeTracker>();
        var changes = await tracker.GetChangesSinceAsync(0, []);

        changes.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesSince_NoChanges_ReturnsEmpty()
    {
        var tracker = _fixture.GetService<IChangeTracker>();
        var gen = await tracker.GetCurrentGenerationAsync();

        // No changes should exist after the current generation
        var changes = await tracker.GetChangesSinceAsync(gen, [0]);
        changes.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesSince_LayerIdFiltering_OnlyReturnsRequestedLayers()
    {
        var tracker = _fixture.GetService<IChangeTracker>();

        // Get changes for a non-existent layer — should be empty
        var changes = await tracker.GetChangesSinceAsync(0, [99999]);
        changes.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesSince_ObjectIdFilter_RestrictsFeedSqlSide()
    {
        var tracker = _fixture.GetService<IChangeTracker>();

        // An id that can never match yields an empty feed (and exercises the SQL-side binding).
        var nonMatching = await tracker.GetChangesSinceAsync(0, [0], new HashSet<long> { long.MaxValue });
        nonMatching.Should().BeEmpty();

        // An empty id set short-circuits to an empty feed.
        var emptyFilter = await tracker.GetChangesSinceAsync(0, [0], new HashSet<long>());
        emptyFilter.Should().BeEmpty();

        // A null filter matches the unfiltered overload; when changes exist, filtering to one of
        // their ids returns exactly that feature's collapsed changes.
        var unfiltered = await tracker.GetChangesSinceAsync(0, [0], objectIds: null);
        var baseline = await tracker.GetChangesSinceAsync(0, [0]);
        unfiltered.Should().BeEquivalentTo(baseline);

        if (unfiltered.Count > 0)
        {
            var targetId = unfiltered[0].ObjectId;
            var filtered = await tracker.GetChangesSinceAsync(0, [0], new HashSet<long> { targetId });
            filtered.Should().NotBeEmpty();
            filtered.Should().OnlyContain(change => change.ObjectId == targetId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesSince_PreservesTheWindowFirstPreImageAcrossCollapsedOperations()
    {
        const int layerId = 990134;
        const int otherLayerId = 990135;
        var tracker = _fixture.GetService<IChangeTracker>();
        var baseline = await tracker.GetCurrentGenerationAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);

        async Task<long> RecordAsync(int layer, long objectId, short operation, string? preAttributes = null)
        {
            await using var command = new Npgsql.NpgsqlCommand("""
                INSERT INTO honua.feature_changes
                    (generation, layer_id, objectid, operation, pre_attributes)
                VALUES (nextval('honua.sync_generation'), @layer, @objectId, @operation, CAST(@preAttributes AS jsonb))
                RETURNING change_id;
                """, connection);
            command.Parameters.AddWithValue("layer", layer);
            command.Parameters.AddWithValue("objectId", objectId);
            command.Parameters.AddWithValue("operation", operation);
            command.Parameters.AddWithValue("preAttributes", (object?)preAttributes ?? DBNull.Value);
            return (long)(await command.ExecuteScalarAsync())!;
        }

        // An insert at the start of the window means the client held no row, even if later
        // updates/deletes recorded images and the same object id was inserted again.
        await RecordAsync(layerId, 1, 1);
        await RecordAsync(layerId, 1, 2, "{}");
        await RecordAsync(layerId, 1, 3, "{}");
        await RecordAsync(layerId, 1, 1);

        // A delete followed by a reinsert is an update to a client that held the original row.
        var firstDelete = await RecordAsync(layerId, 2, 3, "{}");
        await RecordAsync(layerId, 2, 1);

        // A legacy first event has no trustworthy pre-image; a later captured one cannot stand in for it.
        await RecordAsync(layerId, 3, 2);
        await RecordAsync(layerId, 3, 2, "{}");

        var firstUpdate = await RecordAsync(layerId, 4, 2, "{}");
        await RecordAsync(layerId, 4, 3, "{}");
        await RecordAsync(layerId, 5, 1);
        await RecordAsync(layerId, 5, 3, "{}");
        await RecordAsync(otherLayerId, 4, 2, "{}");

        var changes = await tracker.GetChangesSinceAsync(baseline, [layerId]);
        changes.Select(change => change.ObjectId).Should().BeEquivalentTo(PreImageWindowIds);
        changes.Should().OnlyContain(change => change.LayerId == layerId);
        changes.Single(change => change.ObjectId == 1).Should().Match<FeatureChange>(change =>
            change.Operation == FeatureChangeOperation.Insert && change.PreImageChangeId == null);
        changes.Single(change => change.ObjectId == 2).Should().Match<FeatureChange>(change =>
            change.Operation == FeatureChangeOperation.Update && change.PreImageChangeId == firstDelete);
        changes.Single(change => change.ObjectId == 3).Should().Match<FeatureChange>(change =>
            change.Operation == FeatureChangeOperation.Update && change.PreImageChangeId == null);
        changes.Single(change => change.ObjectId == 4).Should().Match<FeatureChange>(change =>
            change.Operation == FeatureChangeOperation.Delete && change.PreImageChangeId == firstUpdate);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task QueryPreChangeObjectIds_UsesPreviousAuditTimestampsForScopeAndReadPolicy()
    {
        var schemaContext = (Honua.Infrastructure.Middleware.SchemaContext)_fixture
            .GetService<Honua.Core.Features.Infrastructure.Abstractions.ISchemaContext>();
        var previousSchema = schemaContext.CurrentSchema;
        schemaContext.CurrentSchema = _fixture.CurrentSchema;
        try
        {
            var created = new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero);
            var beforeUpdate = new DateTimeOffset(2021, 2, 3, 0, 0, 0, TimeSpan.Zero);
            var afterUpdate = new DateTimeOffset(2022, 3, 4, 0, 0, 0, TimeSpan.Zero);
            long objectId;
            long changeId;
            await using (var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!))
            {
                await using (var insert = new Npgsql.NpgsqlCommand("""
                    INSERT INTO features (layer_id, attributes, created_at, updated_at)
                    VALUES (0, '{}'::jsonb, @created, @beforeUpdate)
                    RETURNING objectid;
                    """, connection))
                {
                    insert.Parameters.AddWithValue("created", created);
                    insert.Parameters.AddWithValue("beforeUpdate", beforeUpdate);
                    objectId = (long)(await insert.ExecuteScalarAsync())!;
                }

                await using (var update = new Npgsql.NpgsqlCommand("""
                    UPDATE features SET updated_at = @afterUpdate WHERE objectid = @objectId;
                    """, connection))
                {
                    update.Parameters.AddWithValue("afterUpdate", afterUpdate);
                    update.Parameters.AddWithValue("objectId", objectId);
                    await update.ExecuteNonQueryAsync();
                }

                await using var findChange = new Npgsql.NpgsqlCommand("""
                    SELECT change_id FROM honua.feature_changes
                    WHERE layer_id = 0 AND objectid = @objectId AND operation = 2
                    ORDER BY change_id DESC LIMIT 1;
                    """, connection);
                findChange.Parameters.AddWithValue("objectId", objectId);
                changeId = (long)(await findChange.ExecuteScalarAsync())!;
            }

            var reader = (IPreChangeImageReader)_fixture.GetService<IFeatureReader>();
            static FeatureQuery Query(DateTimeOffset creation, DateTimeOffset update) => new()
            {
                SqlFilter = new SqlFragment("created_at = @p0", [creation]),
                EnforcedSqlFilter = new SqlFragment("updated_at = @p0", [update])
            };

            (await reader.QueryPreChangeObjectIdsAsync(0, Query(created, beforeUpdate), [changeId]))
                .Should().Contain(objectId);
            (await reader.QueryPreChangeObjectIdsAsync(0, Query(created, afterUpdate), [changeId]))
                .Should().NotContain(objectId);
            (await reader.QueryPreChangeObjectIdsAsync(0, Query(created.AddDays(1), beforeUpdate), [changeId]))
                .Should().NotContain(objectId);
        }
        finally
        {
            schemaContext.CurrentSchema = previousSchema;
        }
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task GetChangesSince_PublicObjectIdFilter_FindsDeletedCustomIdChange()
    {
        const int layerId = 990105;
        const long storageObjectId = 190105;
        const long publicObjectId = 700105;
        var tracker = _fixture.GetService<IChangeTracker>();
        var baseGeneration = await tracker.GetCurrentGenerationAsync();

        _fixture.CurrentSchema.Should().NotBeNullOrWhiteSpace();
        await using (var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO honua.feature_changes
                    (generation, layer_id, objectid, public_objectid, operation)
                VALUES
                    (nextval('honua.sync_generation'), @layerId, @storageObjectId, @publicObjectId, 3);
                """;
            command.Parameters.AddWithValue("layerId", layerId);
            command.Parameters.AddWithValue("storageObjectId", storageObjectId);
            command.Parameters.AddWithValue("publicObjectId", publicObjectId);
            await command.ExecuteNonQueryAsync();
        }

        var changes = await tracker.GetChangesSinceAsync(
            baseGeneration,
            [layerId],
            new HashSet<long> { publicObjectId });

        changes.Should().ContainSingle()
            .Which.Should().Match<FeatureChange>(change =>
                change.ObjectId == storageObjectId
                && change.PublicObjectId == publicObjectId
                && change.Operation == FeatureChangeOperation.Delete);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    public async Task ChangeCollapsing_OperationValues_AreValidEnumMembers()
    {
        var tracker = _fixture.GetService<IChangeTracker>();
        var changes = await tracker.GetChangesSinceAsync(0, [0]);

        foreach (var change in changes)
        {
            change.Operation.Should().BeOneOf(
                FeatureChangeOperation.Insert,
                FeatureChangeOperation.Update,
                FeatureChangeOperation.Delete);
        }
    }
}

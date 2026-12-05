// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed partial class FeatureServerMutationScenarioTests : IAsyncLifetime
{
    private const string TestServiceId = "test";
    private const int TestLayerId = 0;
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(
            TestServiceId,
            ["Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.BulkCreate, Operations.BulkUpdate, Operations.BulkDelete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task MutationEndpoints_AcceptValidEdits_AndRoundTripEachState()
    {
        const string serviceApplyPayload = """
            [{"id":0,"adds":[{"attributes":{"name":"mutation-service-apply"},"geometry":{"x":-122.41,"y":37.77}}]}]
            """;
        var serviceApplyResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/applyEdits",
            serviceApplyPayload);
        serviceApplyResponse.Be200Ok();
        using var serviceDocument = JsonDocument.Parse(await serviceApplyResponse.Content.ReadAsStringAsync());
        serviceDocument.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        var serviceAdd = serviceDocument.RootElement[0].GetProperty("addResults")[0];
        serviceAdd.GetProperty("success").GetBoolean().Should().BeTrue();
        var serviceObjectId = serviceAdd.GetProperty("objectId").GetInt64();
        await AssertFeatureNameAsync(serviceObjectId, "mutation-service-apply");

        const string layerApplyPayload = """
            {"adds":[{"attributes":{"name":"mutation-layer-apply"},"geometry":{"x":-122.42,"y":37.78}}]}
            """;
        var layerApplyResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/applyEdits",
            layerApplyPayload);
        var layerApply = await DeserializeEditsAsync(layerApplyResponse);
        layerApply.AddResults.Should().ContainSingle(result => result.Success);
        var layerObjectId = layerApply.AddResults![0].ObjectId!.Value;
        await AssertFeatureNameAsync(layerObjectId, "mutation-layer-apply");

        const string addPayload = """
            {"features":[{"attributes":{"name":"mutation-added"},"geometry":{"x":-122.43,"y":37.79}}]}
            """;
        var addResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/addFeatures",
            addPayload);
        var addResult = await DeserializeEditsAsync(addResponse);
        addResult.AddResults.Should().ContainSingle(result => result.Success);
        var objectId = addResult.AddResults![0].ObjectId!.Value;
        await AssertFeatureNameAsync(objectId, "mutation-added");

        var updatePayload = $$$"""
            {"features":[{"attributes":{"objectid":{{{objectId}}},"name":"mutation-updated"}}],"rollbackOnFailure":true}
            """;
        var updateResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/updateFeatures",
            updatePayload);
        var updateResult = await DeserializeEditsAsync(updateResponse);
        updateResult.UpdateResults.Should().ContainSingle(result => result.Success && result.ObjectId == objectId);
        await AssertFeatureNameAsync(objectId, "mutation-updated");

        var deletePayload = $$$"""{"objectIds":[{{{objectId}}}]}""";
        var deleteResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/deleteFeatures",
            deletePayload);
        var deleteResult = await DeserializeEditsAsync(deleteResponse);
        deleteResult.DeleteResults.Should().ContainSingle(result => result.Success && result.ObjectId == objectId);
        (await ReadFeatureCountAsync(objectId)).Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    public async Task AddFeatures_NullObjectIdAttribute_SucceedsAndAutoGeneratesObjectId()
    {
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "objectid",
            Type = MetadataV2FieldType.Integer,
            Nullable = false,
            Editable = true,
            Description = "Object ID"
        });

        const string addPayload = """
            {"features":[{"attributes":{"objectid":null,"name":"qgis-null-oid"},"geometry":{"x":-122.42,"y":37.76}}]}
            """;
        var response = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/addFeatures",
            addPayload);
        var result = await DeserializeEditsAsync(response);

        result.AddResults.Should().ContainSingle(item => item.Success);
        var createdObjectId = result.AddResults![0].ObjectId!.Value;
        createdObjectId.Should().BeGreaterThan(0);
        await AssertFeatureNameAsync(createdObjectId, "qgis-null-oid");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.BulkCreate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_MissingRequiredField_FailsOnlyThatAddWhenRollbackIsOff()
    {
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "name",
            Type = MetadataV2FieldType.String,
            Nullable = false,
            Description = "Name"
        });

        const string payload = """
            {"rollbackOnFailure":false,"adds":[{"attributes":{"name":"required-ok"},"geometry":{"x":-122.41,"y":37.77}},{"attributes":{"description":"no-name"},"geometry":{"x":-122.42,"y":37.78}}]}
            """;
        var response = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/applyEdits",
            payload);
        var result = await DeserializeEditsAsync(response);

        result.AddResults.Should().HaveCount(2);
        result.AddResults![0].Success.Should().BeTrue();
        result.AddResults[1].Success.Should().BeFalse();
        result.AddResults[1].Error!.Code.Should().Be(GeoServicesEditErrorCodes.ValidationFailed);
        (await ReadCountByNameAsync("required-ok")).Should().Be(1);
        (await ReadCountByWhereAsync("description='no-name'")).Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.BulkCreate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task ApplyEdits_AddWithoutGlobalId_AssignsServerGlobalIdAndCreator()
    {
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "GlobalID",
            Type = MetadataV2FieldType.Uuid,
            Nullable = true,
            Description = "Global ID",
        });
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "created_user",
            Type = MetadataV2FieldType.String,
            Nullable = true,
            Description = "Creator",
        });
        _fixture.UpdateV2ResourceEditing(TestLayerId, new MetadataV2ObjectEditing
        {
            GlobalIdField = "GlobalID",
            CreatorField = "created_user",
            CreatedAtField = "created_date",
            EditorField = "created_user",
            UpdatedAtField = "created_date",
        });

        const string clientGlobalId = "11111111-1111-1111-1111-111111111111";
        var payload = $$$"""
            {"adds":[{"attributes":{"name":"tracked-add","GlobalID":"{{{clientGlobalId}}}","created_user":"forged-editor"},"geometry":{"x":-122.41,"y":37.77}}]}
            """;
        var response = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/applyEdits",
            payload);
        var result = await DeserializeEditsAsync(response);
        result.AddResults.Should().ContainSingle();
        var added = result.AddResults![0];
        added.Success.Should().BeTrue();
        added.GlobalId.Should().NotBeNullOrWhiteSpace();
        added.GlobalId.Should().NotBe(clientGlobalId);
        Guid.TryParse(added.GlobalId, out _).Should().BeTrue();

        var objectId = added.ObjectId!.Value;
        var (storedGlobalId, storedCreator) = await ReadTrackedAttributesAsync(objectId);
        storedGlobalId.Should().Be(added.GlobalId);
        // The Test host authenticates through the dev bypass, whose api_key_id is the
        // subject ResolveOwnerSubject prefers over the display name "admin".
        storedCreator.Should().Be("00000000-0000-0000-0000-000000000001");

        using var metadataResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}?f=json");
        metadataResponse.Be200Ok();
        using var metadata = JsonDocument.Parse(await metadataResponse.Content.ReadAsStringAsync());
        var editFields = metadata.RootElement.GetProperty("editFieldsInfo");
        editFields.GetProperty("creatorField").GetString().Should().Be("created_user");
        editFields.GetProperty("creationDateField").GetString().Should().Be("created_date");
        editFields.GetProperty("editorField").GetString().Should().Be("created_user");
        editFields.GetProperty("editDateField").GetString().Should().Be("created_date");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task MutationEndpoints_RejectInvalidEdits_WithoutChangingStoredState()
    {
        var originalId = await _fixture.InsertFeatureAsync(TestLayerId, "mutation-original");

        const string malformedServiceApply = """[{"id":0,"adds":[{"attributes":{"name":"invalid-service-apply"}}]""";
        var serviceResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/applyEdits",
            malformedServiceApply);
        await serviceResponse.AssertGeoServicesErrorAsync(400);
        (await ReadCountByNameAsync("invalid-service-apply")).Should().Be(0);

        const string invalidLayerApply = """
            {"adds":[{"attributes":{"name":"invalid-layer-apply"},"geometry":{"rings":[[[-122,37],[-122,38],[-121,38],[-122,37]]]}}]}
            """;
        var layerResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/applyEdits",
            invalidLayerApply);
        var layerResult = await DeserializeEditsAsync(layerResponse);
        layerResult.AddResults.Should().ContainSingle(result => !result.Success && result.Error != null);
        (await ReadCountByNameAsync("invalid-layer-apply")).Should().Be(0);

        const string invalidAdd = """
            {"features":[{"attributes":{"name":"invalid-add"},"geometry":{"rings":[[[-122,37],[-122,38],[-121,38],[-122,37]]]}}]}
            """;
        var addResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/addFeatures",
            invalidAdd);
        var addResult = await DeserializeEditsAsync(addResponse);
        addResult.AddResults.Should().ContainSingle(result => !result.Success && result.Error != null);
        (await ReadCountByNameAsync("invalid-add")).Should().Be(0);

        const string invalidUpdate = """
            {"features":[{"attributes":{"objectid":999999999,"name":"invalid-update"}}],"rollbackOnFailure":true}
            """;
        var updateResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/updateFeatures",
            invalidUpdate);
        var updateResult = await DeserializeEditsAsync(updateResponse);
        updateResult.UpdateResults.Should().ContainSingle(result => !result.Success && result.Error != null);
        await AssertFeatureNameAsync(originalId, "mutation-original");

        const string invalidDelete = """{"objectIds":"1,,2"}""";
        var deleteResponse = await PostJsonAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/deleteFeatures",
            invalidDelete);
        await deleteResponse.AssertGeoServicesErrorAsync(400);
        await AssertFeatureNameAsync(originalId, "mutation-original");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ApplyEdits_ConcurrentAttributeOnlyUpdates_PreserveGeometryAndReportSuccess()
    {
        const string path = "/rest/services/test/FeatureServer/0/applyEdits";
        using var add = await PostJsonAsync(path,
            """{"adds":[{"attributes":{"name":"before"},"geometry":{"x":-122.25,"y":37.75,"spatialReference":{"wkid":4326}}}]}""");
        var added = await DeserializeEditsAsync(add);
        var objectId = added.AddResults.Should().ContainSingle(result => result.Success).Subject.ObjectId!.Value;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["updates"] = $$$"""[{"attributes":{"objectid":{{{objectId}}},"name":"after"}}]"""
            });
            using var response = await _fixture.Client.PostAsync(path, form);
            var result = await DeserializeEditsAsync(response);
            result.UpdateResults.Should().ContainSingle(edit => edit.Success && edit.ObjectId == objectId,
                await response.Content.ReadAsStringAsync());
            result.UpdateResults![0].Error.Should().BeNull();
        }));

        using var query = await _fixture.Client.GetAsync(
            $"/rest/services/test/FeatureServer/0/query?f=json&objectIds={objectId}&outFields=*&returnGeometry=true&outSR=4326");
        query.Be200Ok();
        using var document = JsonDocument.Parse(await query.Content.ReadAsStringAsync());
        var feature = document.RootElement.GetProperty("features").EnumerateArray().Single();
        feature.GetProperty("attributes").GetProperty("name").GetString().Should().Be("after");
        feature.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(-122.25);
        feature.GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(37.75);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ApplyEdits_ConcurrentDistinctPartialUpdates_RereadAfterLockedSnapshotChanges()
    {
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "score", Type = MetadataV2FieldType.Integer });
        const string path = "/rest/services/test/FeatureServer/0/applyEdits";
        using var add = await PostJsonAsync(path,
            """{"adds":[{"attributes":{"name":"before","score":0},"geometry":{"x":-122.25,"y":37.75,"spatialReference":{"wkid":4326}}}]}""");
        var added = await DeserializeEditsAsync(add);
        var objectId = added.AddResults.Should().ContainSingle(result => result.Success).Subject.ObjectId!.Value;
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var builder = new Npgsql.NpgsqlCommandBuilder();
        var schema = builder.QuoteIdentifier(_fixture.CurrentSchema!);
        await using (var rowLock = new Npgsql.NpgsqlCommand($"SELECT objectid FROM {schema}.features WHERE layer_id=0 AND objectid=@id FOR UPDATE", connection, transaction))
        {
            rowLock.Parameters.AddWithValue("id", objectId);
            await rowLock.ExecuteScalarAsync();
        }

        // Hold the stored row while all three HTTP requests read and assemble their
        // partial updates. Their write transactions must then wait on this lock.
        var requests = new[]
        {
            $$$"""{"updates":[{"attributes":{"objectid":{{{objectId}}},"name":"after"}}]}""",
            $$$"""{"updates":[{"attributes":{"objectid":{{{objectId}}},"score":29}}]}""",
            $$$$"""{"updates":[{"attributes":{"objectid":{{{{objectId}}}}},"geometry":{"x":-120.5,"y":36.5,"spatialReference":{"wkid":4326}}}]}"""
        };
        var pending = requests.Select(payload => PostJsonAsync(path, payload)).ToArray();
        var waiting = 0L;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (waiting < 3 && DateTime.UtcNow < deadline)
            {
                await using (var refresh = new Npgsql.NpgsqlCommand("SELECT pg_stat_clear_snapshot()", connection, transaction))
                {
                    await refresh.ExecuteNonQueryAsync();
                }
                await using var command = new Npgsql.NpgsqlCommand(
                    """
                    WITH RECURSIVE blocked(pid) AS (
                        SELECT pid FROM pg_stat_activity WHERE @lockPid = ANY(pg_blocking_pids(pid))
                        UNION
                        SELECT activity.pid FROM pg_stat_activity activity
                        JOIN blocked ON blocked.pid = ANY(pg_blocking_pids(activity.pid))
                    ) SELECT count(*) FROM blocked
                    """, connection, transaction);
                command.Parameters.AddWithValue("lockPid", connection.ProcessID);
                waiting = (long)(await command.ExecuteScalarAsync())!;
                if (waiting < 3)
                {
                    await Task.Delay(25);
                }
            }
        }
        finally
        {
            await transaction.RollbackAsync();
        }

        foreach (var response in await Task.WhenAll(pending))
        {
            using (response)
            {
                var result = await DeserializeEditsAsync(response);
                result.UpdateResults.Should().ContainSingle(edit => edit.Success && edit.ObjectId == objectId,
                    await response.Content.ReadAsStringAsync());
            }
        }
        waiting.Should().BeGreaterThanOrEqualTo(3, "all partial requests must assemble against the same blocked row");
        using var query = await _fixture.Client.GetAsync(
            $"/rest/services/test/FeatureServer/0/query?f=json&objectIds={objectId}&outFields=*&returnGeometry=true&outSR=4326");
        query.Be200Ok();
        using var document = JsonDocument.Parse(await query.Content.ReadAsStringAsync());
        var feature = document.RootElement.GetProperty("features").EnumerateArray().Single();
        feature.GetProperty("attributes").GetProperty("name").GetString().Should().Be("after");
        feature.GetProperty("attributes").GetProperty("score").GetInt32().Should().Be(29);
        feature.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(-120.5);
        feature.GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(36.5);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ApplyEdits_MultiRowPartialUpdate_PreservesFieldsAndGeometryCommittedAfterPreRead()
    {
        // A multi-row batch has no snapshot-token guard. Its partial updates must merge
        // onto the row the writer locks, not write back the unlocked pre-read snapshot.
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "score", Type = MetadataV2FieldType.Integer });
        const string path = "/rest/services/test/FeatureServer/0/applyEdits";
        using var add = await PostJsonAsync(path,
            """{"adds":[{"attributes":{"name":"first","score":0},"geometry":{"x":-122.25,"y":37.75,"spatialReference":{"wkid":4326}}},{"attributes":{"name":"second","score":0},"geometry":{"x":-121.25,"y":38.75,"spatialReference":{"wkid":4326}}}]}""");
        var added = await DeserializeEditsAsync(add);
        added.AddResults.Should().HaveCount(2).And.OnlyContain(result => result.Success);
        var firstId = added.AddResults![0].ObjectId!.Value;
        var secondId = added.AddResults[1].ObjectId!.Value;

        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var builder = new Npgsql.NpgsqlCommandBuilder();
        var schema = builder.QuoteIdentifier(_fixture.CurrentSchema!);
        // Another editor changes an unrelated field and the geometry of the first row and holds
        // its row lock until the batch below has pre-read both rows and is waiting to write.
        await using (var concurrent = new Npgsql.NpgsqlCommand(
            $"UPDATE {schema}.features SET attributes = attributes || '{{\"score\":29}}'::jsonb, geometry = ST_SetSRID(ST_Point(-120.5,36.5),4326) WHERE layer_id=0 AND objectid=@id",
            connection, transaction))
        {
            concurrent.Parameters.AddWithValue("id", firstId);
            (await concurrent.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var pending = PostJsonAsync(path,
            $$$"""{"rollbackOnFailure":false,"updates":[{"attributes":{"objectid":{{{firstId}}},"name":"first-after"}},{"attributes":{"objectid":{{{secondId}}},"name":"second-after"}}]}""");
        var waiting = 0L;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (waiting < 1 && DateTime.UtcNow < deadline)
        {
            await using (var refresh = new Npgsql.NpgsqlCommand("SELECT pg_stat_clear_snapshot()", connection, transaction))
            {
                await refresh.ExecuteNonQueryAsync();
            }
            await using var command = new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE @lockPid = ANY(pg_blocking_pids(pid))",
                connection, transaction);
            command.Parameters.AddWithValue("lockPid", connection.ProcessID);
            waiting = (long)(await command.ExecuteScalarAsync())!;
            if (waiting < 1)
            {
                await Task.Delay(25);
            }
        }

        await transaction.CommitAsync();
        waiting.Should().BeGreaterThanOrEqualTo(1, "the batch must pre-read before the concurrent edit commits");

        using (var response = await pending)
        {
            var result = await DeserializeEditsAsync(response);
            result.UpdateResults.Should().HaveCount(2).And.OnlyContain(edit => edit.Success,
                await response.Content.ReadAsStringAsync());
        }

        using var query = await _fixture.Client.GetAsync(
            $"/rest/services/test/FeatureServer/0/query?f=json&objectIds={firstId},{secondId}&outFields=*&returnGeometry=true&outSR=4326");
        query.Be200Ok();
        using var document = JsonDocument.Parse(await query.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("features").EnumerateArray()
            .ToDictionary(feature => feature.GetProperty("attributes").GetProperty("objectid").GetInt64());
        var first = features[firstId];
        first.GetProperty("attributes").GetProperty("name").GetString().Should().Be("first-after");
        first.GetProperty("attributes").GetProperty("score").GetInt32().Should().Be(29,
            "the concurrently committed field must survive the batch");
        first.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(-120.5,
            "omitted geometry must come from the locked row, not the pre-read");
        first.GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(36.5);
        var second = features[secondId];
        second.GetProperty("attributes").GetProperty("name").GetString().Should().Be("second-after");
        second.GetProperty("attributes").GetProperty("score").GetInt32().Should().Be(0);
        second.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(-121.25);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.Query, Operations.Metadata)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task ApplyEdits_NumericPrimaryKeyAndDuplicateIdAttribute_TargetsOnlyPrimaryKey()
    {
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "objectid",
            Type = MetadataV2FieldType.BigInteger,
            Nullable = false
        });
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "gid",
            Type = MetadataV2FieldType.BigInteger,
            SemanticRoles = ["id.primary"]
        });
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "id",
            Type = MetadataV2FieldType.Integer
        });
        const string path = "/rest/services/test/FeatureServer/0/applyEdits";
        // Represent a published source whose physical primary keys are 701/702 and
        // whose unrelated id attribute is duplicated. Canonical storage names the
        // physical key objectid; the resource publishes that key as gid. applyEdits
        // inserts allocate keys and cannot create this pre-existing-key fixture.
        await using (var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync())
        await using (var seed = connection.CreateCommand())
        {
            using var identifierBuilder = new Npgsql.NpgsqlCommandBuilder();
            var schema = identifierBuilder.QuoteIdentifier(_fixture.CurrentSchema!);
            seed.CommandText = $$"""
                INSERT INTO {{schema}}.features (layer_id, objectid, geometry, attributes)
                VALUES (0,701,ST_SetSRID(ST_Point(-122.25,37.75),4326),'{"gid":701,"id":0,"name":"first"}'::jsonb),
                       (0,702,ST_SetSRID(ST_Point(-121.25,38.75),4326),'{"gid":702,"id":0,"name":"second"}'::jsonb)
                """;
            await seed.ExecuteNonQueryAsync();
        }

        using var metadataResponse = await _fixture.Client.GetAsync("/rest/services/test/FeatureServer/0?f=json");
        metadataResponse.Be200Ok();
        using var metadata = JsonDocument.Parse(await metadataResponse.Content.ReadAsStringAsync());
        metadata.RootElement.GetProperty("objectIdField").GetString().Should().Be("gid");

        using var update = await PostJsonAsync(path,
            """{"updates":[{"attributes":{"gid":701,"name":"changed"}}]}""");
        var updated = await DeserializeEditsAsync(update);
        updated.UpdateResults.Should().ContainSingle(result => result.Success && result.ObjectId == 701,
            await update.Content.ReadAsStringAsync());
        await AssertFeatureNameAsync(701, "changed");
        await AssertFeatureNameAsync(702, "second");
        (await ReadFeatureCountAsync(0)).Should().Be(0);

        using var remove = await PostJsonAsync(path, """{"deletes":[701]}""");
        var removed = await DeserializeEditsAsync(remove);
        removed.DeleteResults.Should().ContainSingle(result => result.Success && result.ObjectId == 701);
        (await ReadFeatureCountAsync(701)).Should().Be(0);
        await AssertFeatureNameAsync(702, "second");
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    [Operation(Operations.BulkCreate, Operations.BulkUpdate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task AddAndUpdateFeatures_NumericBooleanWireValues_PersistBooleansAndPreserveIntegerFields(int initial)
    {
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "active",
            Type = MetadataV2FieldType.Boolean,
            Nullable = false
        });
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "rank",
            Type = MetadataV2FieldType.Integer,
            Nullable = false
        });

        // Stock QGIS sends form-encoded GeoServices small-integer Boolean values.
        var addFeatures = $$$"""[{"attributes":{"name":"typed-add","active":{{{initial}}},"rank":{{{initial}}}},"geometry":{"x":-157.8333,"y":21.3555}}]""";
        using var addPayload = JsonDocument.Parse(addFeatures);
        addPayload.RootElement.GetArrayLength().Should().Be(1);
        using var addForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["features"] = addFeatures
        });
        using var addedResponse = await _fixture.Client.PostAsync(
            "/rest/services/test/FeatureServer/0/addFeatures", addForm);
        var added = await DeserializeEditsAsync(addedResponse);
        var objectId = added.AddResults.Should().ContainSingle(result => result.Success).Subject.ObjectId!.Value;
        await AssertPersistedBooleanAsync(objectId, initial);
        await AssertBooleanQueryAsync(objectId, initial);

        var updated = 1 - initial;
        var updateFeatures = $$$"""[{"attributes":{"objectid":{{{objectId}}},"active":{{{updated}}},"rank":{{{updated}}}}}]""";
        using var updatePayload = JsonDocument.Parse(updateFeatures);
        updatePayload.RootElement.GetArrayLength().Should().Be(1);
        using var updateForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["features"] = updateFeatures
        });
        using var updatedResponse = await _fixture.Client.PostAsync(
            "/rest/services/test/FeatureServer/0/updateFeatures", updateForm);
        var result = await DeserializeEditsAsync(updatedResponse);
        result.UpdateResults.Should().ContainSingle(edit => edit.Success && edit.ObjectId == objectId,
            await updatedResponse.Content.ReadAsStringAsync());
        await AssertPersistedBooleanAsync(objectId, updated);
        await AssertBooleanQueryAsync(objectId, updated);
    }

    private async Task AssertBooleanQueryAsync(long objectId, int expected)
    {
        // This common compact point query selects the raw PostGIS JSON response path.
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/test/FeatureServer/0/query?f=json&objectIds={objectId}&outFields=*&returnGeometry=true");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var booleanField = document.RootElement.GetProperty("fields").EnumerateArray()
            .Single(field => field.GetProperty("name").GetString() == "active");
        booleanField.GetProperty("type").GetString().Should().Be("esriFieldTypeSmallInteger");
        var feature = document.RootElement.GetProperty("features").EnumerateArray().Single();
        var attributes = feature.GetProperty("attributes");
        attributes.GetProperty("active").ValueKind.Should().Be(JsonValueKind.Number);
        attributes.GetProperty("active").GetInt32().Should().Be(expected);
        attributes.GetProperty("rank").ValueKind.Should().Be(JsonValueKind.Number);
        attributes.GetProperty("rank").GetInt32().Should().Be(expected);
        feature.GetProperty("geometry").GetProperty("x").GetDouble().Should().BeApproximately(-157.8333, 1e-10);
        feature.GetProperty("geometry").GetProperty("y").GetDouble().Should().BeApproximately(21.3555, 1e-10);
    }

    private async Task AssertPersistedBooleanAsync(long objectId, int expected)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT jsonb_typeof(attributes->'active'), attributes->'active',
                   jsonb_typeof(attributes->'rank'), (attributes->>'rank')::integer
            FROM features WHERE layer_id = 0 AND objectid = @objectId;
            """;
        command.Parameters.AddWithValue("objectId", objectId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("boolean", "persisted attributes must honor the Boolean schema");
        using var boolean = JsonDocument.Parse(reader.GetString(1));
        boolean.RootElement.GetBoolean().Should().Be(expected == 1);
        reader.GetString(2).Should().Be("number", "an Integer field containing 0 or 1 remains numeric");
        reader.GetInt32(3).Should().Be(expected);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ApplyEdits_MultiRowUpdateWithCalculationRule_NeverDerivesFromAStalePreRead()
    {
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "a", Type = MetadataV2FieldType.Integer });
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "b", Type = MetadataV2FieldType.Integer });
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "total", Type = MetadataV2FieldType.Integer });
        await _fixture.UpdateV2ResourceAttributeRulesAsync(TestLayerId,
        [
            new MetadataV2AttributeRule
            {
                Name = "total", Type = MetadataV2AttributeRuleType.Calculation,
                FieldName = "total", ScriptExpression = "$feature.a + $feature.b", IsEnabled = true,
            },
        ]);
        const string path = "/rest/services/test/FeatureServer/0/applyEdits";
        using var add = await PostJsonAsync(path,
            """{"adds":[{"attributes":{"name":"first","a":1,"b":1},"geometry":{"x":-122.25,"y":37.75,"spatialReference":{"wkid":4326}}},{"attributes":{"name":"second","a":1,"b":1},"geometry":{"x":-121.25,"y":38.75,"spatialReference":{"wkid":4326}}}]}""");
        var added = await DeserializeEditsAsync(add);
        added.AddResults.Should().HaveCount(2).And.OnlyContain(result => result.Success);
        var firstId = added.AddResults![0].ObjectId!.Value;
        var secondId = added.AddResults[1].ObjectId!.Value;

        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var concurrent = new Npgsql.NpgsqlCommand(
            $"UPDATE {QuotedSchema()}.features SET attributes = attributes || '{{\"b\":10,\"total\":11}}'::jsonb WHERE layer_id=0 AND objectid=@id",
            connection, transaction))
        {
            concurrent.Parameters.AddWithValue("id", firstId);
            (await concurrent.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var pending = PostJsonAsync(path,
            $$$"""{"rollbackOnFailure":false,"updates":[{"attributes":{"objectid":{{{firstId}}},"a":5}},{"attributes":{"objectid":{{{secondId}}},"a":5}}]}""");
        var waiting = await WaitForBlockedWritersAsync(connection, transaction, expected: 1);
        await transaction.CommitAsync();
        waiting.Should().BeGreaterThanOrEqualTo(1, "the batch must pre-read before the concurrent edit commits");

        using (var response = await pending)
        {
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var result = JsonSerializer.Deserialize(body, FeatureServerJsonContext.Default.ApplyEditsResponse)!;
            var updates = result.UpdateResults!.ToDictionary(edit => edit.ObjectId!.Value);
            updates[firstId].Error?.Code.Should().Be(GeoServicesEditErrorCodes.UpdateConflict, body);
            updates[secondId].Success.Should().BeTrue(body);
        }

        (await ReadIntegerAttributesAsync(firstId, "a", "b", "total")).Should().Equal([1, 10, 11],
            "a rule evaluated on the pre-read b=1 would store total=6 over the committed b=10");
        (await ReadIntegerAttributesAsync(secondId, "a", "b", "total")).Should().Equal(5, 1, 6);
    }

    [IntegrationTest]
    [Operation(Operations.Calculate, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Calculate_RowChangedAfterCandidateRead_EvaluatesTheCommittedRow()
    {
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "visits", Type = MetadataV2FieldType.Integer });
        const string path = "/rest/services/test/FeatureServer/0/applyEdits";
        using var add = await PostJsonAsync(path,
            """{"adds":[{"attributes":{"name":"counted","visits":5},"geometry":{"x":-122.25,"y":37.75,"spatialReference":{"wkid":4326}}}]}""");
        var objectId = (await DeserializeEditsAsync(add)).AddResults.Should().ContainSingle(result => result.Success)
            .Subject.ObjectId!.Value;

        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var concurrent = new Npgsql.NpgsqlCommand(
            $"UPDATE {QuotedSchema()}.features SET attributes = attributes || '{{\"visits\":10}}'::jsonb WHERE layer_id=0 AND objectid=@id",
            connection, transaction))
        {
            concurrent.Parameters.AddWithValue("id", objectId);
            (await concurrent.ExecuteNonQueryAsync()).Should().Be(1);
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["where"] = $"objectid = {objectId}",
            ["calcExpression"] = """[{"field":"visits","sqlExpression":"visits + 1"}]"""
        });
        var pending = _fixture.Client.PostAsync("/rest/services/test/FeatureServer/0/calculate", form);
        var waiting = await WaitForBlockedWritersAsync(connection, transaction, expected: 1);
        await transaction.CommitAsync();
        waiting.Should().BeGreaterThanOrEqualTo(1, "calculate must read its candidates before the concurrent edit commits");

        using var response = await pending;
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("\"success\":true");
        (await ReadIntegerAttributesAsync(objectId, "visits")).Single().Should().Be(11, body);
    }

    private string QuotedSchema()
    {
        using var builder = new Npgsql.NpgsqlCommandBuilder();
        return builder.QuoteIdentifier(_fixture.CurrentSchema!);
    }

    private static async Task<long> WaitForBlockedWritersAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, long expected)
    {
        var waiting = 0L;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (waiting < expected && DateTime.UtcNow < deadline)
        {
            await using (var refresh = new Npgsql.NpgsqlCommand("SELECT pg_stat_clear_snapshot()", connection, transaction))
            {
                await refresh.ExecuteNonQueryAsync();
            }

            await using var command = new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE @lockPid = ANY(pg_blocking_pids(pid))",
                connection, transaction);
            command.Parameters.AddWithValue("lockPid", connection.ProcessID);
            waiting = (long)(await command.ExecuteScalarAsync())!;
            if (waiting < expected)
            {
                await Task.Delay(25);
            }
        }

        return waiting;
    }

    private async Task<int[]> ReadIntegerAttributesAsync(long objectId, params string[] fields)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/query?f=json&objectIds={objectId}&outFields=*");
        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var attributes = document.RootElement.GetProperty("features").EnumerateArray().Single().GetProperty("attributes");
        return fields.Select(field => attributes.GetProperty(field).GetInt32()).ToArray();
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string path, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _fixture.Client.PostAsync(path, content);
    }

    private static async Task<ApplyEditsResponse> DeserializeEditsAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize(body, FeatureServerJsonContext.Default.ApplyEditsResponse)
            ?? throw new InvalidOperationException("Expected an apply-edits response.");
    }

    private async Task AssertFeatureNameAsync(long objectId, string expectedName)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/query?f=json&objectIds={objectId}&returnGeometry=true");
        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var feature = document.RootElement.GetProperty("features").EnumerateArray().Single();
        feature.GetProperty("attributes").GetProperty("name").GetString().Should().Be(expectedName);
    }

    private async Task<int> ReadFeatureCountAsync(long objectId)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/query?f=json&objectIds={objectId}&returnCountOnly=true");
        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("count").GetInt32();
    }

    private async Task<(string? GlobalId, string? Creator)> ReadTrackedAttributesAsync(long objectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT attributes->>'GlobalID', attributes->>'created_user'
            FROM features WHERE layer_id = 0 AND objectid = @objectId;
            """;
        command.Parameters.AddWithValue("objectId", objectId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private Task<int> ReadCountByNameAsync(string name)
        => ReadCountByWhereAsync($"name='{name}'");

    private async Task<int> ReadCountByWhereAsync(string whereClause)
    {
        var where = Uri.EscapeDataString(whereClause);
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/query?f=json&where={where}&returnCountOnly=true");
        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("count").GetInt32();
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests;

public sealed partial class QueryRelatedRecordsEndpointTests
{
    private const long FirstRowParcelNumber = 1001;
    private const long SecondRowParcelNumber = 1;
    private const long UnknownParcelNumber = 5005;
    private const string FirstRowGlobalId = "77777777-7777-7777-7777-777777777777";

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_LayerWithCustomObjectIdField_UsesPublishedObjectIds()
    {
        await UseMutableFixtureAsync();
        await PublishParcelNumberAsObjectIdAsync();

        var byParcelNumber = await QueryRelatedAsync(
            $"objectIds={FirstRowParcelNumber},{SecondRowParcelNumber},{UnknownParcelNumber}");

        RelatedNamesByObjectId(byParcelNumber).Should().BeEquivalentTo(new Dictionary<long, string[]>
        {
            [FirstRowParcelNumber] = ["first-row-owner"],
            [SecondRowParcelNumber] = ["second-row-owner"],
            [UnknownParcelNumber] = []
        });

        var counts = await QueryRelatedAsync(
            $"objectIds={FirstRowParcelNumber},{UnknownParcelNumber}&returnCountOnly=true");
        counts.RelatedRecordGroups.Select(group => (group.ObjectId, group.Count))
            .Should().Equal((FirstRowParcelNumber, 1L), (UnknownParcelNumber, 0L));

        var byGlobalId = await QueryRelatedByGlobalIdsAsync(FirstRowGlobalId);
        RelatedNamesByObjectId(byGlobalId).Should().BeEquivalentTo(new Dictionary<long, string[]>
        {
            [FirstRowParcelNumber] = ["first-row-owner"]
        });
    }

    private static Dictionary<long, string[]> RelatedNamesByObjectId(QueryRelatedRecordsResponse response)
        => response.RelatedRecordGroups.ToDictionary(
            group => group.ObjectId,
            group => group.RelatedRecords!.Select(record => record.Attributes["name"]!.ToString()!).ToArray());

    private async Task<QueryRelatedRecordsResponse> QueryRelatedAsync(string selector)
    {
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?{selector}" +
            $"&relationshipId={TestRelationshipId}&outFields=*&returnGeometry=false");
        response.Be200Ok();
        return JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(),
            FeatureServerJsonContext.Default.QueryRelatedRecordsResponse)!;
    }

    private async Task PublishParcelNumberAsObjectIdAsync()
    {
        _mutableFixture!.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "objectid",
            Type = MetadataV2FieldType.BigInteger,
            Nullable = false
        });
        _mutableFixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "parcel_no",
            Type = MetadataV2FieldType.BigInteger,
            SemanticRoles = ["id.primary"]
        });
        await SeedGlobalIdOnFirstFeatureAsync("GlobalID", FirstRowGlobalId);

        await using var connection = await _mutableFixture.Postgres.GetConnectionAsync(_mutableFixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE features
            SET attributes = attributes || jsonb_build_object('parcel_no', CASE objectid WHEN 1 THEN @first ELSE @second END)
            WHERE layer_id = 0 AND objectid IN (1, 2);
            DELETE FROM features WHERE layer_id = 1 AND attributes->>'related_id' IN ('1', '2');
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (1, NULL, '{"name":"first-row-owner","related_id":1}'),
                   (1, NULL, '{"name":"second-row-owner","related_id":2}');
            """;
        command.Parameters.AddWithValue("first", FirstRowParcelNumber);
        command.Parameters.AddWithValue("second", SecondRowParcelNumber);
        await command.ExecuteNonQueryAsync();
    }
}

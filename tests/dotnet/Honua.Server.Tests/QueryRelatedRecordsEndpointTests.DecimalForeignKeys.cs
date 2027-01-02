// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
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
    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithTrailingZeroDecimalForeignKey_StampsMatchingOriginOnly()
    {
        await UseMutableFixtureAsync();
        await SeedDecimalForeignKeyRelationshipAsync(relationshipId: 3);
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=812,5&relationshipId=3&outFields=*&returnGeometry=false");
        response.Be200Ok();

        var queryResponse = JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(), FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);
        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().HaveCount(2);
        RelatedIds(queryResponse, originObjectId: 812L).Should().BeEquivalentTo(new long[] { 9101L, 9102L });
        RelatedIds(queryResponse, originObjectId: 5L).Should().BeEmpty();
    }

    private async Task SeedDecimalForeignKeyRelationshipAsync(int relationshipId)
    {
        var keyField = new MetadataV2Field { Name = "decimal_key", Type = MetadataV2FieldType.Double, Nullable = true };
        _mutableFixture!.UpdateV2ResourceSchemaField(TestLayerId, keyField);
        _mutableFixture.UpdateV2ResourceSchemaField(1, keyField);
        var decimalRelationship = new MetadataV2Relationship
        {
            Id = relationshipId.ToString(CultureInfo.InvariantCulture),
            Name = "Decimal Key Relationship",
            RelatedResourceId = "res-layer-1",
            Role = "esriRelRoleOrigin",
            OriginField = "decimal_key",
            DestinationField = "decimal_key",
            GeoServicesRelationshipId = relationshipId
        };
        await _mutableFixture.UpdateV2ResourceAsync(
            TestLayerId, resource => resource with { Relationships = [.. resource.Relationships, decimalRelationship] });
        await using var connection = await _mutableFixture.Postgres.GetConnectionAsync(_mutableFixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE features SET attributes = attributes || jsonb_build_object('decimal_key', 9.00::numeric(10,2)) WHERE layer_id = 0 AND objectid = 5;
            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                (812, 0, ST_SetSRID(ST_MakePoint(-122.4, 37.6), 4326), jsonb_build_object('name', 'Origin 812', 'decimal_key', 5.00::numeric(10,2))),
                (9101, 1, ST_SetSRID(ST_MakePoint(-122.4, 37.6), 4326), jsonb_build_object('name', 'Decimal Child 1', 'decimal_key', 5.00::numeric(10,2))),
                (9102, 1, ST_SetSRID(ST_MakePoint(-122.4, 37.6), 4326), jsonb_build_object('name', 'Decimal Child 2', 'decimal_key', 5.00::numeric(10,2)));
            """;
        await command.ExecuteNonQueryAsync();
    }
}

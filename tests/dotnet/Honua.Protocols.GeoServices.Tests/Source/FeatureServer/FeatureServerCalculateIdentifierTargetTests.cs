// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// The object id addresses the row that calculate updates, so a calculated object id sends the other values to another row.
[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerCalculateIdentifierTargetTests : IAsyncLifetime
{
    private const string CalculatePath = "/rest/services/test/FeatureServer/0/calculate";
    private const string PopulationTarget = """{"field":"population","value":99}""";

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public async Task Calculate_OrdinaryField_ChangesOnlyTheMatchedRow()
    {
        var matched = await InsertAsync("matched");
        await InsertAsync("neighbour");
        var before = await ReadRowsAsync();

        var body = await PostFormAsync(new($"objectid={matched}", $"[{PopulationTarget}]"));

        var after = await ReadRowsAsync();
        after.Where(row => row.Key != matched).Should().BeEquivalentTo(before.Where(row => row.Key != matched));
        after[matched].Should().NotBe(before[matched], body);
    }

    [IntegrationTheory]
    [InlineData("objectid", """{"field":"objectid","value":{neighbour}}""")]
    [InlineData("objectid", """{"field":"objectid","sqlExpression":"objectid + 1"}""")]
    [InlineData("OBJECTID", """{"field":"OBJECTID","value":{neighbour}}""")]
    [InlineData("OBJECTID", """{"field":"OBJECTID","sqlExpression":"objectid + 1"}""")]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public Task Calculate_ObjectIdField_IsRefusedAndChangesNoRow(string field, string target)
        => AssertRefusedAsync(field, target);

    [IntegrationTheory]
    [InlineData("gid", """{"field":"gid","value":{neighbour}}""")]
    [InlineData("gid", """{"field":"gid","sqlExpression":"gid + 1"}""")]
    [InlineData("GID", """{"field":"GID","value":{neighbour}}""")]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public Task Calculate_ObjectIdPublishedUnderAnotherName_IsRefusedAndChangesNoRow(string field, string target)
    {
        _fixture.UpdateV2ResourceSchemaField(WebAppFixture.TestLayerId, new MetadataV2Field
        {
            Name = "gid",
            Type = MetadataV2FieldType.BigInteger,
            SemanticRoles = ["id.primary"]
        });
        return AssertRefusedAsync(field, target);
    }

    [IntegrationTheory]
    [InlineData("GlobalID", """{"field":"GlobalID","value":"22222222-2222-2222-2222-222222222222"}""")]
    [InlineData("GlobalID", """{"field":"GlobalID","sqlExpression":"name"}""")]
    [InlineData("globalid", """{"field":"globalid","value":"22222222-2222-2222-2222-222222222222"}""")]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public Task Calculate_GlobalIdField_IsRefusedAndChangesNoRow(string field, string target)
    {
        _fixture.UpdateV2ResourceSchemaField(WebAppFixture.TestLayerId, new MetadataV2Field
        {
            Name = "GlobalID",
            Type = MetadataV2FieldType.Uuid,
            Nullable = true
        });
        _fixture.UpdateV2ResourceEditing(WebAppFixture.TestLayerId, new MetadataV2ObjectEditing { GlobalIdField = "GlobalID" });
        return AssertRefusedAsync(field, target);
    }

    [IntegrationTest]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public async Task Calculate_ObjectIdConstantOverManyMatchedRows_IsRefusedAndChangesNoRow()
    {
        var first = await InsertAsync("matched");
        await InsertAsync("matched");
        var last = await InsertAsync("matched");
        var neighbour = await InsertAsync("neighbour");
        var before = await ReadRowsAsync();

        var body = await PostFormAsync(new(
            $"objectid >= {first} AND objectid <= {last}",
            $$"""[{"field":"objectid","value":{{neighbour}}},{{PopulationTarget}}]"""));

        (await ReadRowsAsync()).Should().BeEquivalentTo(before, body);
        AssertBadRequestNaming("objectid", body);
    }

    [IntegrationTheory]
    [InlineData("json")]
    [InlineData("query")]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public async Task Calculate_ObjectIdFieldOutsideAForm_IsRefusedAndChangesNoRow(string placement)
    {
        var matched = await InsertAsync("matched");
        var neighbour = await InsertAsync("neighbour");
        var before = await ReadRowsAsync();
        var request = new CalculateRequest(
            $"objectid={matched}",
            $$"""[{"field":"objectid","value":{{neighbour}}},{{PopulationTarget}}]""");

        using var response = placement == "json"
            ? await _fixture.Client.PostAsJsonAsync(CalculatePath, request.Parameters)
            : await _fixture.Client.PostAsync(
                CalculatePath + "?" + string.Join('&', request.Parameters.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}")),
                new FormUrlEncodedContent([]));
        var body = await response.Content.ReadAsStringAsync();

        (await ReadRowsAsync()).Should().BeEquivalentTo(before, body);
        AssertBadRequestNaming("objectid", body);
    }

    private async Task AssertRefusedAsync(string field, string target)
    {
        var matched = await InsertAsync("matched");
        var neighbour = await InsertAsync("neighbour");
        neighbour.Should().Be(matched + 1);
        var before = await ReadRowsAsync();
        var calculated = target.Replace("{neighbour}", neighbour.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var body = await PostFormAsync(new("name='matched'", $"[{calculated},{PopulationTarget}]"));

        (await ReadRowsAsync()).Should().BeEquivalentTo(before, body);
        AssertBadRequestNaming(field, body);
    }

    private static void AssertBadRequestNaming(string field, string body)
    {
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out var error).Should().BeTrue(body);
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetProperty("details")[0].GetString().Should().Contain($"'{field}'", body);
    }

    private async Task<string> PostFormAsync(CalculateRequest request)
    {
        using var form = new FormUrlEncodedContent(request.Parameters);
        using var response = await _fixture.Client.PostAsync(CalculatePath, form);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<long> InsertAsync(string name)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layer, ST_SetSRID(ST_MakePoint(-122.4, 37.7), 4326), jsonb_build_object('name', @name::text, 'population', 1))
            RETURNING objectid
            """;
        command.Parameters.AddWithValue("layer", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("name", name);
        var objectId = Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

        await using var publishKey = connection.CreateCommand();
        publishKey.CommandText = "UPDATE features SET attributes = attributes || jsonb_build_object('gid', objectid) WHERE objectid = @id";
        publishKey.Parameters.AddWithValue("id", objectId);
        await publishKey.ExecuteNonQueryAsync();
        return objectId;
    }

    private async Task<Dictionary<long, string>> ReadRowsAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT objectid, coalesce(ST_AsText(geometry), 'no geometry') || ' ' || attributes::text
            FROM features WHERE layer_id = @layer ORDER BY objectid
            """;
        command.Parameters.AddWithValue("layer", WebAppFixture.TestLayerId);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<long, string>();
        while (await reader.ReadAsync())
        {
            rows.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetString(1));
        }

        return rows;
    }

    private sealed record CalculateRequest(string Where, string CalcExpression)
    {
        public Dictionary<string, string> Parameters => new()
        {
            ["where"] = Where,
            ["calcExpression"] = CalcExpression,
            ["f"] = "json"
        };
    }
}

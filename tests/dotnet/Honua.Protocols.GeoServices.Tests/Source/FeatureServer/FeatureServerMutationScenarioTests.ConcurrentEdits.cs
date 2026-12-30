// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerMutationScenarioTests
{
    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ApplyEdits_MultiRowUpdateWithCalculationRule_NeverDerivesFromAStalePreRead()
    {
        await UseTotalCalculationRuleAsync();
        var (firstId, secondId) = await AddTwoRuleFeaturesAsync();

        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await StageConcurrentAttributeUpdateAsync(transaction, firstId, """{"b":10,"total":11}""");

        var pending = PostJsonAsync(ApplyEditsPath,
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
    [Operation(Operations.ApplyEdits, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ApplyEdits_MultiRowUpdateWithSubtypeDomains_RejectsStaleSubtypeSnapshot()
    {
        ConfigureSubtypeDomainOverrides();
        var (firstId, secondId) = await AddTwoSubtypeFeaturesAsync();

        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await StageConcurrentAttributeUpdateAsync(transaction, firstId, """{"kind":2,"status":"archived"}""");

        var pending = PostJsonAsync(ApplyEditsPath,
            $$$"""{"rollbackOnFailure":false,"updates":[{"attributes":{"objectid":{{{firstId}}},"status":"closed"}},{"attributes":{"objectid":{{{secondId}}},"status":"closed"}}]}""");
        var waiting = await WaitForBlockedWritersAsync(connection, transaction, expected: 1);
        await transaction.CommitAsync();
        waiting.Should().BeGreaterThanOrEqualTo(1, "the batch must pre-read before the concurrent subtype change commits");

        using (var response = await pending)
        {
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var result = JsonSerializer.Deserialize(body, FeatureServerJsonContext.Default.ApplyEditsResponse)!;
            var updates = result.UpdateResults!.ToDictionary(edit => edit.ObjectId!.Value);
            updates[firstId].Success.Should().BeFalse(body);
            (updates[firstId].Error?.Code).Should().Be(GeoServicesEditErrorCodes.UpdateConflict, body);
            updates[secondId].Success.Should().BeTrue(body);
        }

        (await ReadStringAttributeAsync(firstId, "status")).Should().Be("archived");
        (await ReadStringAttributeAsync(secondId, "status")).Should().Be("closed");
    }

    [IntegrationTest]
    [Operation(Operations.Calculate, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Calculate_RowChangedAfterCandidateRead_EvaluatesTheCommittedRow()
    {
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "visits", Type = MetadataV2FieldType.Integer });
        using var add = await PostJsonAsync(ApplyEditsPath,
            """{"adds":[{"attributes":{"name":"counted","visits":5},"geometry":{"x":-122.25,"y":37.75,"spatialReference":{"wkid":4326}}}]}""");
        var objectId = (await DeserializeEditsAsync(add)).AddResults.Should().ContainSingle(result => result.Success)
            .Subject.ObjectId!.Value;

        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await StageConcurrentAttributeUpdateAsync(transaction, objectId, """{"visits":10}""");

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

    private const string ApplyEditsPath = "/rest/services/test/FeatureServer/0/applyEdits";

    private async Task UseTotalCalculationRuleAsync()
    {
        foreach (var field in new[] { "a", "b", "total" })
        {
            _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = field, Type = MetadataV2FieldType.Integer });
        }

        await _fixture.UpdateV2ResourceAttributeRulesAsync(TestLayerId,
        [
            new MetadataV2AttributeRule
            {
                Name = "total", Type = MetadataV2AttributeRuleType.Calculation,
                FieldName = "total", ScriptExpression = "$feature.a + $feature.b", IsEnabled = true,
            },
        ]);
    }

    private async Task<(long FirstId, long SecondId)> AddTwoRuleFeaturesAsync()
    {
        using var add = await PostJsonAsync(ApplyEditsPath,
            """{"adds":[{"attributes":{"name":"first","a":1,"b":1},"geometry":{"x":-122.25,"y":37.75,"spatialReference":{"wkid":4326}}},{"attributes":{"name":"second","a":1,"b":1},"geometry":{"x":-121.25,"y":38.75,"spatialReference":{"wkid":4326}}}]}""");
        var added = await DeserializeEditsAsync(add);
        added.AddResults.Should().HaveCount(2).And.OnlyContain(result => result.Success);
        return (added.AddResults![0].ObjectId!.Value, added.AddResults[1].ObjectId!.Value);
    }

    private async Task StageConcurrentAttributeUpdateAsync(Npgsql.NpgsqlTransaction transaction, long objectId, string attributePatch)
    {
        await using var concurrent = new Npgsql.NpgsqlCommand(
            $"UPDATE {QuotedSchema()}.features SET attributes = attributes || @patch::jsonb WHERE layer_id=0 AND objectid=@id",
            transaction.Connection, transaction);
        concurrent.Parameters.AddWithValue("patch", attributePatch);
        concurrent.Parameters.AddWithValue("id", objectId);
        (await concurrent.ExecuteNonQueryAsync()).Should().Be(1);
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

    private async Task<string?> ReadStringAttributeAsync(long objectId, string field)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/query?f=json&objectIds={objectId}&outFields=*");
        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var attributes = document.RootElement.GetProperty("features").EnumerateArray().Single().GetProperty("attributes");
        return attributes.GetProperty(field).GetString();
    }

    private void ConfigureSubtypeDomainOverrides()
    {
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "kind", Type = MetadataV2FieldType.Integer });
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String });
        _fixture.UpdateV2ResourceSubtypes(0, new MetadataV2Subtypes
        {
            SubtypeField = "kind",
            Subtypes =
            [
                CreateStatusSubtype(1, "Standard", ("open", "Open"), ("closed", "Closed")),
                CreateStatusSubtype(2, "Restricted", ("archived", "Archived")),
            ],
        });
    }

    private static MetadataV2Subtype CreateStatusSubtype(int code, string name, params (string Code, string Label)[] values)
        => new()
        {
            Code = JsonSerializer.SerializeToElement(code),
            Name = name,
            FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>(StringComparer.OrdinalIgnoreCase)
            {
                ["status"] = new()
                {
                    Domain = new MetadataV2FieldDomain
                    {
                        Type = "codedValue",
                        Name = $"status_{code}",
                        CodedValues = values
                            .Select(v => new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement(v.Code), Name = v.Label })
                            .ToArray(),
                    },
                },
            },
        };

    private async Task<(long FirstId, long SecondId)> AddTwoSubtypeFeaturesAsync()
    {
        using var add = await PostJsonAsync(ApplyEditsPath,
            """{"adds":[{"attributes":{"name":"first","kind":1,"status":"open"},"geometry":{"x":-122.25,"y":37.75,"spatialReference":{"wkid":4326}}},{"attributes":{"name":"second","kind":1,"status":"open"},"geometry":{"x":-121.25,"y":38.75,"spatialReference":{"wkid":4326}}}]}""");
        var added = await DeserializeEditsAsync(add);
        added.AddResults.Should().HaveCount(2).And.OnlyContain(result => result.Success);
        return (added.AddResults![0].ObjectId!.Value, added.AddResults[1].ObjectId!.Value);
    }
}

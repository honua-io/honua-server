// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataApplyResultOptionsTests : IClassFixture<ODataProHost>
{
    private const string Features = "/odata/Layers(0)/Features";

    private readonly HttpClient _client;

    public ODataApplyResultOptionsTests(ODataProHost host) => _client = host.Fixture.Client;

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Apply_WithTop_ReturnsOnlyTheFirstAggregatedRows()
    {
        var all = await GetRowsAsync("$apply=groupby((state))&$orderby=state");
        all.Count.Should().BeGreaterThan(2);

        var top = await GetRowsAsync("$apply=groupby((state))&$orderby=state&$top=2");

        top.Select(StateOf).Should().Equal(all.Take(2).Select(StateOf));
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Apply_WithSkip_SkipsAggregatedRows()
    {
        var all = await GetRowsAsync("$apply=groupby((state))&$orderby=state");

        var skipped = await GetRowsAsync("$apply=groupby((state))&$orderby=state&$skip=1");

        skipped.Select(StateOf).Should().Equal(all.Skip(1).Select(StateOf));
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Apply_WithOrderbyDescending_SortsAggregatedRows()
    {
        var rows = await GetRowsAsync("$apply=groupby((state),aggregate($count as n))&$orderby=state desc");

        var states = rows.Select(StateOf).OfType<string>().ToList();
        states.Should().HaveCountGreaterThan(1);
        states.Should().BeInDescendingOrder(StringComparer.Ordinal);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Apply_WithOrderbyOnAggregateAlias_SortsByTheAggregate()
    {
        var rows = await GetRowsAsync("$apply=groupby((state),aggregate(population with sum as total))&$orderby=total desc,state");

        var totals = rows
            .Select(row => row.GetProperty("total"))
            .Where(total => total.ValueKind == JsonValueKind.Number)
            .Select(total => total.GetDouble())
            .ToList();
        totals.Should().HaveCountGreaterThan(1);
        totals.Should().BeInDescendingOrder();
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Apply_WithCount_ReportsTheAggregatedRowCountBeforePaging()
    {
        var all = await GetRowsAsync("$apply=groupby((state))");

        using var document = await GetDocumentAsync("$apply=groupby((state))&$count=true&$top=1");

        document.RootElement.GetProperty("@odata.count").GetInt64().Should().Be(all.Count);
        document.RootElement.GetProperty("value").GetArrayLength().Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Apply_WithCountDistinctOnText_CountsDistinctValues()
    {
        var groups = await GetRowsAsync("$apply=groupby((state))");
        var distinctStates = groups.Select(StateOf).OfType<string>().Count();

        var rows = await GetRowsAsync("$apply=aggregate(state with countdistinct as states)");

        rows.Should().ContainSingle().Which.GetProperty("states").GetInt32().Should().Be(distinctStates);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Apply_FilterMatchingNothing_WithOrderbyAndCount_ReturnsAnEmptyCountedPage()
    {
        var response = await _client.GetAsync(
            $"{Features}?$apply=filter(population lt 0)&$orderby=population&$count=true");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);

        var root = JsonElement.Parse(text);
        root.GetProperty("value").GetArrayLength().Should().Be(0);
        root.GetProperty("@odata.count").GetInt64().Should().Be(0);
    }

    [IntegrationTheory]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [InlineData("$apply=aggregate(name with sum as s)", "'sum' on 'name': it is not a numeric field")]
    [InlineData("$apply=aggregate(name with average as s)", "'average' on 'name': it is not a numeric field")]
    [InlineData("$apply=groupby((state),aggregate(notes with max as m))", "'max' on 'notes': it is not a numeric field")]
    [InlineData("$apply=aggregate(nope with sum as s)", "Unknown field 'nope' in $apply.")]
    [InlineData("$apply=groupby((nope))", "Unknown field 'nope' in $apply.")]
    [InlineData("$apply=aggregate(population with median as m)", "Unsupported aggregate function 'median'")]
    [InlineData("$apply=groupby((state))&$orderby=population", "$orderby names 'population', which is not a property of the $apply result.")]
    [InlineData("$apply=compute(population plus 2 as x)", "Invalid $compute expression segment 'population plus 2 as x'.")]
    [InlineData("$apply=compute(population add 1 as dup,population mul 2 as dup)", "Duplicate $compute alias 'dup'.")]
    [InlineData("$apply=compute(population div 1000 as Population)", "$compute alias 'Population' conflicts with an existing field or reserved property.")]
    [InlineData("$apply=compute(population add 1 as objectid)", "$compute alias 'objectid' conflicts with an existing field or reserved property.")]
    [InlineData("$apply=aggregate(geometry with count as n)", "Unknown field 'geometry' in $apply.")]
    [InlineData("$apply=groupby((geometry))", "Unknown field 'geometry' in $apply.")]
    [InlineData("$apply=groupby((state),aggregate(population with sum as STATE))", "Duplicate or colliding alias 'STATE' in $apply.")]
    [InlineData("$apply=aggregate(population with sum as X,area_sq_km with sum as X)", "Duplicate or colliding alias 'X' in $apply.")]
    public async Task Apply_WithRefusedRequest_NamesTheCause(string query, string expectedMessage)
    {
        var response = await _client.GetAsync($"{Features}?{query}");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        JsonElement.Parse(text).GetProperty("error").GetProperty("message").GetString()
            .Should().Contain(expectedMessage);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Apply_SumOverFiftyThousandRows_MatchesSql()
    {
        await using var fixture = await ODataProHost.StartPrivateAsync();
        var (expectedTotal, expectedCount) = await SeedBulkCitiesAsync(fixture, 50_000);

        var response = await fixture.Client.GetAsync(
            $"{Features}?$apply=aggregate(population with sum as total,$count as n)");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);

        using var document = JsonDocument.Parse(text);
        var row = document.RootElement.GetProperty("value").EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("n").GetInt64().Should().Be(expectedCount);
        row.GetProperty("total").GetDouble().Should().Be(expectedTotal);
    }

    private static async Task<(long ExpectedTotal, long ExpectedCount)> SeedBulkCitiesAsync(
        WebAppFixture fixture,
        int rowCount)
    {
        await using var connection = new NpgsqlConnection(fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        using var builder = new NpgsqlCommandBuilder();
        var schema = builder.QuoteIdentifier(fixture.CurrentSchema!);

        await using var transaction = await connection.BeginTransactionAsync();
        await using (var skipTrigger = new NpgsqlCommand("SET LOCAL honua.snapshot_load = 'on'", connection, transaction))
        {
            await skipTrigger.ExecuteNonQueryAsync();
        }

        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO {schema}.features (objectid, layer_id, geometry, attributes) " +
            "SELECT g, 0, NULL, jsonb_build_object('objectid', g, 'name', 'Bulk ' || g, 'population', g - 10000, 'state', 'BulkState') " +
            "FROM generate_series(10001, $1) AS g;",
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue(10_000 + rowCount);
            await insert.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();

        await using var sum = new NpgsqlCommand(
            $"SELECT COALESCE(SUM((attributes->>'population')::bigint), 0), COUNT(*) FROM {schema}.features WHERE layer_id = 0;",
            connection);
        await using var reader = await sum.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static string? StateOf(JsonElement row)
        => row.GetProperty("state") is { ValueKind: JsonValueKind.String } state ? state.GetString() : null;

    private async Task<List<JsonElement>> GetRowsAsync(string query)
    {
        using var document = await GetDocumentAsync(query);
        return document.RootElement.GetProperty("value").EnumerateArray().Select(row => row.Clone()).ToList();
    }

    private async Task<JsonDocument> GetDocumentAsync(string query)
    {
        var response = await _client.GetAsync($"{Features}?{query}");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonDocument.Parse(text);
    }
}

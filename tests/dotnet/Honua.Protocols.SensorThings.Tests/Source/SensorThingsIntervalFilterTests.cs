// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using static Honua.Server.Tests.Features.Protocols.SensorThings.SensorThingsTestData;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Collection("Database")]
[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsIntervalFilterTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = PublicReadHost();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("phenomenonTime gt 2026-03-31T00:00:00Z", "Second")]
    [InlineData("phenomenonTime ge 2026-04-01T00:00:00Z", "Second")]
    [InlineData("phenomenonTime lt 2026-03-04T00:00:00Z", "First")]
    [InlineData("phenomenonTime lt 2026-03-03T00:00:00Z", "")]
    [InlineData("phenomenonTime le 2026-03-03T00:00:00Z", "First")]
    [InlineData("phenomenonTime gt '2026-03-31T00:00:00Z'", "Second")]
    [InlineData("phenomenonTime gt '2026-03-31T14:00:00-10:00'", "")]
    [InlineData("2026-03-31T00:00:00Z lt phenomenonTime", "Second")]
    [InlineData("phenomenonTime eq '2026-03-01T00:00:00Z/2026-03-03T00:00:00Z'", "First")]
    [InlineData("phenomenonTime lt now()", "First,Second")]
    [InlineData("resultTime gt 2026-03-31T00:00:00Z", "Second")]
    [InlineData("phenomenonTime eq resultTime", "First,Second,Empty")]
    [InlineData("phenomenonTime le resultTime", "First,Second,Empty")]
    [InlineData("phenomenonTime ge resultTime", "First,Second,Empty")]
    [InlineData("phenomenonTime le '2026-03-01T00:00:00Z/2026-03-03T00:00:00Z'", "First")]
    [InlineData("phenomenonTime le '2026-03-01T00:00:00Z/2026-03-04T00:00:00Z'", "")]
    [InlineData("phenomenonTime lt resultTime", "")]
    [InlineData("phenomenonTime eq null", "Empty")]
    [InlineData("phenomenonTime ne null", "First,Second")]
    [InlineData("phenomenonTime in (null)", "Empty")]
    [InlineData("phenomenonTime in ('2026-03-01T00:00:00Z/2026-03-03T00:00:00Z', null)", "First,Empty")]
    [InlineData("not (phenomenonTime in ('2026-03-01T00:00:00Z/2026-03-03T00:00:00Z', null))", "Second")]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Datastreams")]
    public async Task DatastreamFilter_OnAComputedTime_ComparesTheBoundsOfTheInterval(string filter, string expected)
    {
        await CreateDatastreamsAsync();

        var names = await ReadNamesAsync(_fixture, "Datastreams?$filter=" + Uri.EscapeDataString($"id gt 1 and ({filter})"));

        names.Should().BeEquivalentTo(expected.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    [IntegrationTheory]
    [InlineData("Datastream/phenomenonTime gt 2026-03-31T00:00:00Z", 3)]
    [InlineData("Datastream/phenomenonTime lt 2026-03-04T00:00:00Z", 1, 2)]
    [InlineData("Datastream/phenomenonTime eq '2026-03-01T00:00:00Z/2026-03-03T00:00:00Z'", 1, 2)]
    [InlineData("not (Datastream/resultTime gt 2026-03-31T00:00:00Z)", 1, 2)]
    [InlineData("Datastream/phenomenonTime le Datastream/resultTime", 1, 2, 3)]
    [InlineData("Datastream/phenomenonTime ge phenomenonTime", 1, 3)]
    [InlineData("Datastream/phenomenonTime eq null")]
    [InlineData("Datastream/resultTime ne null", 1, 2, 3)]
    [InlineData("validTime gt 2026-03-31T00:00:00Z", 3)]
    [InlineData("validTime lt '2026-03-03T01:00:00+02:00'", 1)]
    [InlineData("validTime eq '2026-04-01T00:00:00Z/2026-05-01T00:00:00Z'", 3)]
    [InlineData("validTime in ('2026-04-01T00:00:00Z/2026-05-01T00:00:00Z')", 3)]
    [InlineData("validTime in (null)", 2)]
    [InlineData("validTime in ('2026-04-01T00:00:00Z/2026-05-01T00:00:00Z', null)", 2, 3)]
    [InlineData("not (validTime in ('2026-04-01T00:00:00Z/2026-05-01T00:00:00Z', null))", 1)]
    [InlineData("not (validTime in (null))", 1, 3)]
    [InlineData("validTime gt phenomenonTime", 1)]
    [InlineData("validTime eq null", 2)]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Observations")]
    public async Task ObservationFilter_OnAnInterval_ComparesItsBounds(string filter, params int[] expected)
    {
        await CreateDatastreamsAsync();

        var page = await ReadAsync(_fixture, "Observations?$filter=" + Uri.EscapeDataString($"Datastream/id gt 1 and ({filter})"));

        page["value"]!.AsArray().Select(static entity => entity!["result"]!.GetValue<int>()).Should().BeEquivalentTo(expected);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Things")]
    public async Task ThingFilter_OnTheTimeOfItsDatastreams_ComparesTheBoundsOfTheInterval()
    {
        await CreateDatastreamsAsync();

        (await ReadNamesAsync(_fixture, "Things?$filter=" + Uri.EscapeDataString("Datastreams/phenomenonTime gt 2026-03-31T00:00:00Z")))
            .Should().ContainSingle();
        (await ReadNamesAsync(_fixture, "Things?$filter=" + Uri.EscapeDataString("Datastreams/phenomenonTime gt 2026-05-31T00:00:00Z")))
            .Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Observations")]
    public async Task ObservationFilter_OnTheTimeOfItsDatastream_ReadsThatIntervalOncePerDatastream()
    {
        await CreateDatastreamsAsync();
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISensorThingsEntityStore>();
        var endedEarlier = new BinaryExpression(
            new PropertyReference("Datastream/phenomenonTime"), BinaryOperator.LessThan, new Literal(DateTimeOffset.UnixEpoch, LiteralType.DateTime));

        var plan = await ExplainAsync(store.TranslateFilter("Observations", endedEarlier));

        plan.Should().Contain("InitPlan").And.NotContain("SubPlan", "a SubPlan runs again for every Observation");
    }

    [IntegrationTheory]
    [InlineData("Datastreams?$filter=", "phenomenonTime gt 'yesterday'")]
    [InlineData("Datastreams?$filter=", "phenomenonTime gt 5")]
    [InlineData("Datastreams?$filter=", "phenomenonTime eq '2026-03-03T00:00:00Z/2026-03-01T00:00:00Z'")]
    [InlineData("Datastreams?$filter=", "year(phenomenonTime) eq 2026")]
    [InlineData("Datastreams?$filter=", "contains(resultTime,'2026')")]
    [InlineData("Datastreams?$filter=", "phenomenonTime gt name")]
    [InlineData("Datastreams?$orderby=", "year(phenomenonTime)")]
    [InlineData("Observations?$filter=", "validTime gt 'soon'")]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Datastreams")]
    [Endpoint("GET /sta/v1.1/Observations")]
    public async Task Interval_InAnExpressionThatNeedsOneInstant_IsRefused(string resource, string expression)
    {
        using var response = await _fixture.Client.GetAsync("/sta/v1.1/" + resource + Uri.EscapeDataString(expression));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Datastreams")]
    public async Task DatastreamOrder_ByAComputedTime_StillWorks()
    {
        await CreateDatastreamsAsync();

        (await ReadNamesAsync(_fixture, "Datastreams?$filter=" + Uri.EscapeDataString("id gt 1 and phenomenonTime ne null") + "&$orderby=" + Uri.EscapeDataString("phenomenonTime desc")))
            .Should().Equal("Second", "First");
    }

    private async Task<string> ExplainAsync(SqlFragment filter)
    {
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        var predicate = filter.Sql.Replace("__honua_sensing_base__", "honua", StringComparison.Ordinal);
        command.CommandText = $"EXPLAIN SELECT 1 FROM honua.sta_observation d WHERE {predicate}";
        command.Parameters.AddWithValue("p0", filter.Parameters.Single()!);
        await using var reader = await command.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        return string.Join('\n', lines);
    }

    private async Task CreateDatastreamsAsync()
    {
        var feature = await CreateFeatureAsync(_fixture);
        var first = await CreateAsync(_fixture, "Datastreams", MeasurementDatastream("First", Reference(1)));
        var second = await CreateAsync(_fixture, "Datastreams", MeasurementDatastream("Second", Reference(1)));
        await CreateAsync(_fixture, "Datastreams", MeasurementDatastream("Empty", Reference(1)));
        foreach (var (result, datastream, time, validTime) in new[]
        {
            (1, first, "2026-03-01T00:00:00Z", "2026-03-01T12:00:00Z/2026-03-02T00:00:00Z"),
            (2, first, "2026-03-03T00:00:00Z", null),
            (3, second, "2026-04-01T00:00:00Z", "2026-04-01T00:00:00Z/2026-05-01T00:00:00Z")
        })
        {
            await CreateAsync(_fixture, "Observations", new JsonObject
            {
                ["result"] = result,
                ["phenomenonTime"] = time,
                ["resultTime"] = time,
                ["validTime"] = validTime,
                ["Datastream"] = Reference(datastream),
                ["FeatureOfInterest"] = Reference(feature)
            });
        }
    }
}

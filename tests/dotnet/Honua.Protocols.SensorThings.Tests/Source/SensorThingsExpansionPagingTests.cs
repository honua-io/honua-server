// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using static Honua.Server.Tests.Features.Protocols.SensorThings.SensorThingsTestData;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

// OGC 18-088 9.3.3.6: a service that returns part of a requested set gives the client a nextLink to the rest.
[Collection("Database")]
[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsExpansionPagingTests : IAsyncLifetime
{
    private const int ObservationsPerDatastream = 101;
    private const int MaximumRelatedEntities = 2000;

    private readonly WebAppFixture _fixture = PublicReadHost();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData(15)]
    [InlineData(25)]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Datastreams")]
    public async Task ExpandObservations_OfBusyDatastreams_LeadsToEveryObservation(int datastreams)
    {
        await SeedAsync(datastreams);
        var next = "Datastreams?$filter=" + Uri.EscapeDataString("startswith(name,'Busy')") + "&$expand=Observations";
        var seen = new List<long>();

        while (next is not null)
        {
            var page = await ReadAsync(_fixture, next);
            var entities = page["value"]!.AsArray();
            entities.Should().NotBeEmpty();
            entities.Sum(static entity => entity!["Observations"]!.AsArray().Count).Should().BeInRange(1, MaximumRelatedEntities);
            foreach (var entity in entities)
            {
                seen.AddRange(await ReadObservationIdsAsync(entity!.AsObject()));
            }

            next = page["@iot.nextLink"]?.GetValue<string>();
        }

        seen.Should().OnlyHaveUniqueItems().And.HaveCount(datastreams * ObservationsPerDatastream);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Things({id})")]
    public async Task ExpandOneThing_WithMoreRelatedEntitiesThanOneAnswerHolds_LinksToTheRest()
    {
        await SeedAsync(25);

        var thing = await ReadAsync(
            _fixture, "Things(1)?$expand=" + Uri.EscapeDataString("Datastreams($filter=startswith(name,'Busy');$expand=Observations,Sensor)"));

        var datastreams = thing["Datastreams"]!.AsArray();
        datastreams.Should().HaveCount(25).And.OnlyContain(static datastream => datastream!["Sensor"] != null);
        datastreams.Sum(static datastream => datastream!["Observations"]!.AsArray().Count + 2).Should().BeLessThanOrEqualTo(MaximumRelatedEntities);
        var seen = new List<long>();
        foreach (var datastream in datastreams)
        {
            seen.AddRange(await ReadObservationIdsAsync(datastream!.AsObject()));
        }

        seen.Should().OnlyHaveUniqueItems().And.HaveCount(25 * ObservationsPerDatastream);
    }

    [IntegrationTheory]
    [InlineData(20, "$top=99")]
    [InlineData(25, "$count=true")]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Things({id})")]
    public async Task ExpandOneThing_WithEmptyCollectionsAfterTheCut_GivesThemNoLink(int busyDatastreams, string options)
    {
        await SeedAsync(busyDatastreams);
        await using (var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO honua.sta_datastream (
                    name, description, observation_type, unit_name, unit_symbol, unit_definition, thing_id, sensor_id, observed_property_id)
                SELECT 'Busy but silent ' || g, d.description, d.observation_type, d.unit_name, d.unit_symbol, d.unit_definition,
                       d.thing_id, d.sensor_id, d.observed_property_id
                FROM honua.sta_datastream d CROSS JOIN generate_series(1, 10) AS g
                WHERE d.id = 1
                """;
            await command.ExecuteNonQueryAsync();
        }

        var thing = await ReadAsync(
            _fixture, "Things(1)?$expand=" + Uri.EscapeDataString($"Datastreams($filter=startswith(name,'Busy');$expand=Observations({options}))"));

        var datastreams = thing["Datastreams"]!.AsArray();
        datastreams.Sum(static datastream => datastream!["Observations"]!.AsArray().Count).Should().Be(MaximumRelatedEntities - busyDatastreams - 10);
        datastreams.Where(static datastream => datastream!["name"]!.GetValue<string>().Contains("silent", StringComparison.Ordinal))
            .Should().HaveCount(10).And.OnlyContain(static datastream => datastream!["Observations@iot.nextLink"] == null);
    }

    private async Task<List<long>> ReadObservationIdsAsync(JsonObject datastream)
    {
        var ids = datastream["Observations"]!.AsArray().Select(static entity => Id(entity!)).ToList();
        var next = datastream["Observations@iot.nextLink"]?.GetValue<string>();
        while (next is not null)
        {
            var page = await ReadAsync(_fixture, next);
            ids.AddRange(page["value"]!.AsArray().Select(static entity => Id(entity!)));
            next = page["@iot.nextLink"]?.GetValue<string>();
        }

        return ids;
    }

    private async Task SeedAsync(int datastreams)
    {
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH added AS (
                INSERT INTO honua.sta_datastream (
                    name, description, observation_type, unit_name, unit_symbol, unit_definition,
                    thing_id, sensor_id, observed_property_id)
                SELECT 'Busy ' || g, d.description, d.observation_type, d.unit_name, d.unit_symbol, d.unit_definition,
                       d.thing_id, d.sensor_id, d.observed_property_id
                FROM honua.sta_datastream d CROSS JOIN generate_series(1, @datastreams) AS g
                WHERE d.id = 1
                RETURNING id)
            INSERT INTO honua.sta_observation (datastream_id, phenomenon_time, result_time, result)
            SELECT added.id, moment, moment, 20
            FROM added CROSS JOIN generate_series(1, @observations) AS n
            CROSS JOIN LATERAL (SELECT TIMESTAMPTZ '2026-01-01T00:00:00Z' + n * INTERVAL '1 hour' AS moment) AS times;
            """;
        command.Parameters.AddWithValue("datastreams", datastreams);
        command.Parameters.AddWithValue("observations", ObservationsPerDatastream);
        await command.ExecuteNonQueryAsync();
    }
}

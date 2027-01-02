// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
public sealed class OgcClassicWmsTemporalQueryTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private readonly ConcurrentQueue<string> _commands = new();

    public async Task InitializeAsync()
    {
        _fixture.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<NpgsqlDataSource>(_ =>
        {
            var builder = new NpgsqlDataSourceBuilder(_fixture.Postgres.ConnectionString);
            builder.ConfigureTracing(tracing => tracing.ConfigureCommandEnrichmentCallback(
                (_, command) => _commands.Enqueue(command.CommandText)));
            return builder.Build();
        })));
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("2023-07-01T00:00:00Z", "event_date", 1)]
    [InlineData("2024-06-15T12:00:00Z", null, 2)]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_TemporalProbes_ReadFirstMatchWithoutWindowCount(string instant, string? endField, int expectedProbes)
    {
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, temporal: new MetadataV2ObjectTemporal
        {
            StartTimeField = "timestamp",
            EndTimeField = endField,
        });
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        _commands.Clear();

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=8&HEIGHT=8&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME={instant}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        var probes = _commands.Where(sql => sql.Contains("NULL::bytea", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase)).ToArray();
        probes.Should().HaveCount(expectedProbes, "the captured SQL was {0}", string.Join('\n', _commands));
        probes.Should().OnlyContain(sql => !sql.Contains("COUNT(", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task Wms_GetMap_WhenTemporalExtentQueryFails_ReturnsServerErrorInsteadOfIgnoringTime()
    {
        var reader = CreateFailingTemporalExtentReader();
        await using var fixture = await CreateTemporalFailureFixtureAsync(reader);
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0" +
            $"&BBOX=-90,-180,90,180&WIDTH=8&HEIGHT=8&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}" +
            "&STYLES=&FORMAT=image/png&TIME=2024-06-15T12:00:00Z");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, body);
        body.Should().Contain("ServiceExceptionReport");
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task Wms_GetFeatureInfo_WhenTemporalExtentQueryFails_ReturnsServerErrorInsteadOfIgnoringTime()
    {
        var reader = CreateFailingTemporalExtentReader();
        await using var fixture = await CreateTemporalFailureFixtureAsync(reader);
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0" +
            $"&BBOX=-90,-180,90,180&WIDTH=8&HEIGHT=8&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}" +
            $"&QUERY_LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&INFO_FORMAT=application/json&I=4&J=4" +
            "&TIME=2024-06-15T12:00:00Z");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, body);
        body.Should().Contain("ServiceExceptionReport");
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_NearestTime_PrefersCloserIntervalEndOverLaterStart()
    {
        await InsertIntervalFeatureAsync(9201, "2030-01-01T00:00:00Z", "2030-01-10T00:00:00Z");
        await InsertIntervalFeatureAsync(9202, "2030-01-15T00:00:00Z", "2030-01-20T00:00:00Z");
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, temporal: new MetadataV2ObjectTemporal
        {
            StartTimeField = "timestamp",
            EndTimeField = "event_date",
        });

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=8&HEIGHT=8&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2030-01-11T00:00:00Z");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.TryGetValues("Warning", out var warnings).Should().BeTrue();
        warnings.Should().Contain(warning => warning.Contains("2030-01-10T00:00:00Z", StringComparison.Ordinal));
    }

    private static IFeatureReader CreateFailingTemporalExtentReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, []));
        reader.GetTemporalExtentAsync(
                WebAppFixture.TestLayerId,
                "timestamp",
                TemporalPropertyType.DateTime,
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<TemporalExtentResult?>(
                new InvalidOperationException("Simulated temporal extent timeout")));
        return reader;
    }

    private static async Task<WebAppFixture> CreateTemporalFailureFixtureAsync(IFeatureReader reader)
    {
        var fixture = new WebAppFixture();
        fixture.ReplaceRequestService(reader);
        await fixture.InitializeAsync();
        fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, temporal: new MetadataV2ObjectTemporal
        {
            StartTimeField = "timestamp",
        });
        return fixture;
    }

    private async Task InsertIntervalFeatureAsync(long objectId, string startTime, string endTime)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (objectid, layer_id, geometry, attributes)
            VALUES (@objectId, @layerId, ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326),
                jsonb_build_object('objectid', @objectId, 'timestamp', @startTime, 'event_date', @endTime))
            """;
        command.Parameters.AddWithValue("objectId", objectId);
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("startTime", startTime);
        command.Parameters.AddWithValue("endTime", endTime);
        await command.ExecuteNonQueryAsync();
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database")]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerGenerateKmlLimitTests : IAsyncLifetime
{
    private const int LayerFeatureLimit = 2;

    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        LimitTestServiceFeaturesPerLayer(LayerFeatureLimit);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task GenerateKml_LayerOverTheFeatureLimit_RefusesInsteadOfTruncating()
    {
        await InsertFeaturesAsync(LayerFeatureLimit + 1);

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/generateKml?layers={WebAppFixture.TestLayerId}&f=kml");

        var content = await response.Content.ReadAsStringAsync();
        await response.AssertGeoServicesErrorAsync(400);
        content.Should().Contain($"more than {LayerFeatureLimit} features");
    }

    private void LimitTestServiceFeaturesPerLayer(int maxFeaturesPerLayer)
    {
        var provider = _fixture.GetService<TestMetadataV2GraphProvider>();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        provider.SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            Services = [.. graph.Services.Select(service => IsTestService(service)
                ? service with { Settings = (service.Settings ?? new MetadataV2ServiceSettings()) with { MaxFeaturesPerLayer = maxFeaturesPerLayer } }
                : service)],
        }, schema: _fixture.CurrentSchema);
    }

    private static bool IsTestService(MetadataV2Service service)
        => string.Equals(service.Metadata.Id, WebAppFixture.TestServiceId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(service.Metadata.Name, WebAppFixture.TestServiceId, StringComparison.OrdinalIgnoreCase);

    private async Task InsertFeaturesAsync(int count)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT @layerId, NULL, jsonb_build_object('name', 'kml-' || n)
            FROM generate_series(1, @count) AS n;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("count", count);
        await command.ExecuteNonQueryAsync();
    }
}

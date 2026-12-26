// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database")]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerGenerateKmlGeometryCollectionTests
{
    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task GenerateKml_LayerWithGeometryCollections_EmitsMultiGeometryWithoutFailing()
    {
        await using var fixture = new WebAppFixture().UsePrivateDatabase();
        await fixture.InitializeAsync();
        await InsertGeometryCollectionsAsync(fixture);

        using var response = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/generateKml?layers={WebAppFixture.TestLayerId}&f=kml");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var document = XDocument.Parse(body);
        XNamespace kml = "http://www.opengis.net/kml/2.2";
        var placemarks = document.Descendants(kml + "Placemark").ToArray();

        var mixed = placemarks.Single(p => p.Element(kml + "name")?.Value == "gc-mixed");
        var mixedMulti = mixed.Element(kml + "MultiGeometry");
        mixedMulti.Should().NotBeNull(body);
        mixedMulti!.Element(kml + "Point").Should().NotBeNull();
        mixedMulti.Element(kml + "LineString").Should().NotBeNull();
        mixedMulti.Descendants(kml + "coordinates").Last().Value.Should().Be("0,0 1,0 1,1 0,1 0,0");

        var nested = placemarks.Single(p => p.Element(kml + "name")?.Value == "gc-nested");
        var nestedMulti = nested.Element(kml + "MultiGeometry");
        nestedMulti.Should().NotBeNull(body);
        nestedMulti!.Element(kml + "Point").Should().NotBeNull();
        nestedMulti.Element(kml + "LineString").Should().NotBeNull();

        var empty = placemarks.Single(p => p.Element(kml + "name")?.Value == "gc-empty");
        empty.Element(kml + "MultiGeometry").Should().BeNull("empty collections emit no geometry element");
    }

    private static async Task InsertGeometryCollectionsAsync(WebAppFixture fixture)
    {
        var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes) VALUES
                (@layerId, ST_GeomFromText('GEOMETRYCOLLECTION(POINT(1 2), LINESTRING(0 0, 2 3), POLYGON((0 0, 0 1, 1 1, 1 0, 0 0)))', 4326), '{"name":"gc-mixed"}'::jsonb),
                (@layerId, ST_GeomFromText('GEOMETRYCOLLECTION(POINT(3 4), GEOMETRYCOLLECTION(LINESTRING(5 6, 7 8)))', 4326), '{"name":"gc-nested"}'::jsonb),
                (@layerId, ST_GeomFromText('GEOMETRYCOLLECTION EMPTY', 4326), '{"name":"gc-empty"}'::jsonb);
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        await command.ExecuteNonQueryAsync();
    }
}

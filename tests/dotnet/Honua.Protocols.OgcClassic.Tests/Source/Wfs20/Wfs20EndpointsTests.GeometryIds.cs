// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    private static readonly XNamespace Gml32 = "http://www.opengis.net/gml/3.2";

    private static readonly HashSet<string> GmlGeometryElementNames =
        ["Point", "LineString", "Curve", "Polygon", "Surface", "MultiPoint", "MultiCurve", "MultiSurface", "MultiGeometry"];

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_MultiPartGeometries_GiveEveryGeometryAUniqueGmlId()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        await InsertGeometryAsync(fixture, "MULTIPOINT((1 2),(3 4))");
        await InsertGeometryAsync(fixture, "MULTIPOINT((5 6),(7 8))");

        var response = await fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&COUNT=100");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var geometries = XDocument.Parse(content).Descendants()
            .Where(element => element.Name.Namespace == Gml32 && GmlGeometryElementNames.Contains(element.Name.LocalName))
            .ToList();
        geometries.Count(element => element.Name.LocalName == "MultiPoint").Should().Be(2);
        var ids = geometries.Select(element => (string?)element.Attribute(Gml32 + "id")).ToList();
        ids.Should().OnlyContain(id => !string.IsNullOrEmpty(id));
        XDocument.Parse(content).Descendants()
            .Select(element => (string?)element.Attribute(Gml32 + "id"))
            .Where(id => id is not null)
            .Should().OnlyHaveUniqueItems();
    }

    private static async Task InsertGeometryAsync(WebAppFixture fixture, string wkt)
    {
        var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_GeomFromText(@wkt), 4326), jsonb_build_object('name', 'multi-part'))
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("wkt", wkt);
        await command.ExecuteNonQueryAsync();
    }
}

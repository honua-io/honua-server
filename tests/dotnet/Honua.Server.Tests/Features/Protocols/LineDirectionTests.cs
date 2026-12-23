// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Protocols;

// OGC API Features reads a GeoJSON page with one query when it reports an exact count and another when it may not.
public sealed class DatabaseEncodedPages : IAsyncLifetime
{
    public WebAppFixture Host { get; } = new();

    public WebAppFixture HostWithoutExactCount { get; } = new WebAppFixture().ConfigureWebHost(static builder =>
        builder.UseSetting("OgcFeatures:NumberMatchedPolicy", "OmitWhenExpensive"));

    public async Task InitializeAsync()
    {
        await Host.InitializeAsync();
        await HostWithoutExactCount.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await HostWithoutExactCount.DisposeAsync();
        await Host.DisposeAsync();
    }
}

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20)]
public sealed class LineDirectionTests(DatabaseEncodedPages pages) : IClassFixture<DatabaseEncodedPages>
{
    private const string GetFeature = "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer";
    private const string Items = "/ogc/features/collections/{layer}/items";

    // protects=a page returns the vertices of lines and multi-lines in stored order, on the PostGIS version the tests run against; fails_when=an output format that the database encodes reverses a line; no_claim=formats the server encodes itself, or PostGIS versions the tests do not run against
    [IntegrationTheory]
    [InlineData($"{Items}?f=json")]
    [InlineData($"{Items}?f=gml")]
    [InlineData(GetFeature)]
    [InlineData($"{GetFeature}&OUTPUTFORMAT=application/json")]
    [InlineData("/rest/services/{service}/MapServer/generateKml?layers={layer}&f=kml")]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task ReadPage_Lines_KeepTheirStoredVertexOrder(string pathTemplate)
    {
        await StoreOnlyAsync(
            pages.Host,
            "LINESTRING(11.5 1, 12.5 2, 13.5 3)",
            "MULTILINESTRING((21.5 1, 22.5 2), (23.5 3, 24.5 4))");

        var body = await ReadAsync(pages.Host, pathTemplate);

        AssertInOrder(body, "11.5", "12.5", "13.5");
        AssertInOrder(body, "21.5", "22.5");
        AssertInOrder(body, "23.5", "24.5");
    }

    // protects=a page returns the vertices of a line inside a collection in stored order; fails_when=an output format that the database encodes reverses it, or orienting the polygon next to it turns the line; no_claim=KML, which the database cannot write for a collection
    [IntegrationTheory]
    [InlineData($"{Items}?f=json")]
    [InlineData($"{Items}?f=gml")]
    [InlineData(GetFeature)]
    [InlineData($"{GetFeature}&OUTPUTFORMAT=application/json")]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    public async Task ReadPage_LineInACollection_KeepsItsStoredVertexOrder(string pathTemplate)
    {
        await StoreOnlyAsync(
            pages.Host,
            "GEOMETRYCOLLECTION(POINT(31.5 1), LINESTRING(32.5 2, 33.5 3, 34.5 4), POLYGON((40 0, 40 9, 49 9, 40 0)))");

        var body = await ReadAsync(pages.Host, pathTemplate);

        AssertInOrder(body, "32.5", "33.5", "34.5");
    }

    // protects=OGC API Features keeps the stored vertex order when it leaves out the exact count; fails_when=the query behind that page reverses a line; no_claim=other protocols, which do not use this setting
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task ReadPage_WithoutExactCount_KeepsTheStoredVertexOrder()
    {
        var host = pages.HostWithoutExactCount;
        await StoreOnlyAsync(host, "LINESTRING(11.5 1, 12.5 2, 13.5 3)");

        var body = await ReadAsync(host, $"{Items}?f=json");

        AssertInOrder(body, "11.5", "12.5", "13.5");
    }

    private static void AssertInOrder(string body, params string[] longitudes)
        => Regex.IsMatch(body, string.Join(".{1,40}?", longitudes.Select(Regex.Escape)), RegexOptions.Singleline)
            .Should().BeTrue($"{string.Join(", ", longitudes)} is the stored order in {body}");

    private static async Task<string> ReadAsync(WebAppFixture host, string pathTemplate)
    {
        var path = pathTemplate
            .Replace("{layer}", $"{WebAppFixture.TestLayerId}", StringComparison.Ordinal)
            .Replace("{service}", WebAppFixture.TestServiceId, StringComparison.Ordinal);
        using var response = await host.Client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private static async Task StoreOnlyAsync(WebAppFixture host, params string[] geometries)
    {
        await using var connection = await host.Postgres.GetConnectionAsync(host.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM features WHERE layer_id = @layerId;
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT @layerId, ST_GeomFromText(wkt, 4326), '{"name":"directed"}'::jsonb FROM unnest(@geometries) AS wkt;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("geometries", geometries);
        await command.ExecuteNonQueryAsync();
    }
}

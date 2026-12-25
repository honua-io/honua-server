// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const double SquareCentreToleranceMetres = 100;

    [IntegrationTheory]
    [InlineData(3851, 175.0, -41.0)]
    [InlineData(2326, 114.2, 22.3)]
    [InlineData(3879, 25.0, 60.2)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task NorthingFirstCrs_FeatureItems_WriteTheNorthingFirst(int srid, double longitude, double latitude)
    {
        var layer = await PublishProjectedSquareAsync(srid, SquareAround(longitude, latitude));
        var (easting, northing) = await ReadStoredCentreAsync();

        ExpectCentre(await ItemsCentreAsync(layer.StorageLayerId, EpsgUri(srid)), (northing, easting));
        ExpectCentre(await ItemsCentreAsync(layer.StorageLayerId, EpsgUri(3857)), ToWebMercator(longitude, latitude));
        ExpectDegrees(await ItemsCentreAsync(layer.StorageLayerId, EpsgUri(4326)), (latitude, longitude));
        ExpectDegrees(
            await ItemsCentreAsync(layer.StorageLayerId, "http://www.opengis.net/def/crs/OGC/1.3/CRS84"), (longitude, latitude));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Wfs20)]
    [Endpoint("GET /wfs")]
    public async Task NorthingFirstCrs_WfsFeaturesAndFilters_UseTheNorthingFirst()
    {
        await PublishProjectedSquareAsync(3851, SquareAround(175, -41));
        var (easting, northing) = await ReadStoredCentreAsync();
        var getFeature = "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0"
            + $"&TYPENAMES={await ReadWfsTypeNameAsync()}&SRSNAME=urn:ogc:def:crs:EPSG::3851";

        ExpectCentre(CentreOf(ReadPositions(await GetTextAsync(getFeature))), (northing, easting));
        ReadPositions(await GetTextAsync(getFeature + FilterAround(northing, easting))).Should().NotBeEmpty();
        ReadPositions(await GetTextAsync(getFeature + FilterAround(easting, northing))).Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Protocol(TestProtocols.Wms13)]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task NorthingFirstCrs_WmsBox_StartsWithTheNorthing()
    {
        await PublishProjectedSquareAsync(3851, SquareAround(175, -41));
        var (easting, northing) = await ReadStoredCentreAsync();
        const double half = 20000;
        var view = new MapView((easting - half, northing - half), (easting + (3 * half), northing + half), 512);
        var northingFirst = string.Create(
            CultureInfo.InvariantCulture,
            $"{view.LowerLeft.Y:R},{view.LowerLeft.X:R},{view.UpperRight.Y:R},{view.UpperRight.X:R}");

        await ExpectDrawnAsync(WmsMapUrl("1.3.0", $"CRS=EPSG:3851&BBOX={northingFirst}", view), view, (easting, northing));
        await ExpectDrawnAsync(WmsMapUrl("1.1.1", $"SRS=EPSG:3851&BBOX={view.Bbox}", view), view, (easting, northing));
    }

    private static string EpsgUri(int srid) => $"http://www.opengis.net/def/crs/EPSG/0/{srid}";

    private static string FilterAround(double first, double second)
        => "&FILTER=" + Uri.EscapeDataString(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2"><fes:BBOX>
            <gml:Envelope srsName="urn:ogc:def:crs:EPSG::3851">
            <gml:lowerCorner>{first - 100} {second - 100}</gml:lowerCorner><gml:upperCorner>{first + 100} {second + 100}</gml:upperCorner>
            </gml:Envelope></fes:BBOX></fes:Filter>
            """));

    private static void ExpectCentre((double First, double Second) centre, (double First, double Second) expected)
    {
        centre.First.Should().BeApproximately(expected.First, SquareCentreToleranceMetres);
        centre.Second.Should().BeApproximately(expected.Second, SquareCentreToleranceMetres);
    }

    private static void ExpectDegrees((double First, double Second) centre, (double First, double Second) expected)
    {
        centre.First.Should().BeApproximately(expected.First, 0.001);
        centre.Second.Should().BeApproximately(expected.Second, 0.001);
    }

    private async Task<(double Easting, double Northing)> ReadStoredCentreAsync()
    {
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT avg(ST_X(p.geom)), avg(ST_Y(p.geom)) FROM public.{_tableName} t, ST_DumpPoints(t.geom) p WHERE p.path[3] <= 4";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetDouble(0), reader.GetDouble(1));
    }

    private async Task<(double First, double Second)> ItemsCentreAsync(int collectionId, string crs)
    {
        using var items = JsonDocument.Parse(await GetTextAsync(
            $"/ogc/features/collections/{collectionId}/items?f=json&crs={Uri.EscapeDataString(crs)}"));
        var ring = items.RootElement.GetProperty("features")[0].GetProperty("geometry").GetProperty("coordinates")[0][0];
        return CentreOf([.. ring.EnumerateArray().Select(static position => (position[0].GetDouble(), position[1].GetDouble()))]);
    }

    private async Task<string> ReadWfsTypeNameAsync()
    {
        var capabilities = XDocument.Parse(await GetTextAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0"));
        return Uri.EscapeDataString(capabilities.Descendants().Where(static element => element.Name.LocalName == "FeatureType")
            .Select(static type => type.Elements().Single(static element => element.Name.LocalName == "Name").Value)
            .Single(name => name.EndsWith(_tableName, StringComparison.OrdinalIgnoreCase)));
    }

    private static (double First, double Second)[] ReadPositions(string gml)
        => [.. XDocument.Parse(gml).Descendants()
            .Where(static element => element.Name.LocalName == "posList")
            .SelectMany(static list => list.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Chunk(2))
            .Select(static pair => (
                double.Parse(pair[0], CultureInfo.InvariantCulture), double.Parse(pair[1], CultureInfo.InvariantCulture)))];

    // The last position repeats the first one.
    private static (double First, double Second) CentreOf((double First, double Second)[] ring)
        => (ring.SkipLast(1).Average(static position => position.First), ring.SkipLast(1).Average(static position => position.Second));

    private async Task<string> GetTextAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{path}: {body}");
        return body;
    }
}

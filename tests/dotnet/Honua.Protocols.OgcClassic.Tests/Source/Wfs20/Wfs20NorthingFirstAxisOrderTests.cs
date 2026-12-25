// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Collection("Database")]
[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20NorthingFirstAxisOrderTests : IAsyncLifetime
{
    private const string TypeName = "Test_Layer";
    private const int LaeaEuropeSrid = 3035;
    private const string LaeaEuropeUrn = "urn:ogc:def:crs:EPSG::3035";
    private const double LaeaNorthing = 3210000;
    private const double LaeaEasting = 4321000;
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Community);

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("2.0.0")]
    [InlineData("1.1.0")]
    [Operation(Operations.Create, Operations.Query)]
    [Endpoint("POST /wfs")]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Transaction_InsertInNorthingFirstCrs_ReadsBackIdenticalPositionAndMatchesBbox(string version)
    {
        var name = $"laea-axis-{version}";
        var resourceId = await InsertLaeaPointAsync(version, name);

        var laeaPosition = await ReadPositionAsync(resourceId, LaeaEuropeUrn);
        laeaPosition.First.Should().BeApproximately(LaeaNorthing, 0.01);
        laeaPosition.Second.Should().BeApproximately(LaeaEasting, 0.01);

        var geographicPosition = await ReadPositionAsync(resourceId, "urn:ogc:def:crs:EPSG::4326");
        geographicPosition.First.Should().BeApproximately(52, 1e-6);
        geographicPosition.Second.Should().BeApproximately(10, 1e-6);

        var bbox = string.Create(
            CultureInfo.InvariantCulture,
            $"{LaeaNorthing - 1000},{LaeaEasting - 1000},{LaeaNorthing + 1000},{LaeaEasting + 1000},{LaeaEuropeUrn}");
        var bboxBody = await GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}&BBOX={Uri.EscapeDataString(bbox)}");
        bboxBody.Should().Contain(name);
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs10, "GetFeature")]
    public async Task GetFeature_FilterInNorthingFirstCrs_MatchesInEachVersionsAxisOrder()
    {
        const string name = "laea-axis-filter";
        await InsertLaeaPointAsync("2.0.0", name);
        var north = (Min: LaeaNorthing - 1000, Max: LaeaNorthing + 1000);
        var east = (Min: LaeaEasting - 1000, Max: LaeaEasting + 1000);

        var fesFilter = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:BBOX><fes:ValueReference>shape</fes:ValueReference>
                <gml:Envelope srsName="{LaeaEuropeUrn}">
                  <gml:lowerCorner>{north.Min} {east.Min}</gml:lowerCorner>
                  <gml:upperCorner>{north.Max} {east.Max}</gml:upperCorner>
                </gml:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """);
        (await GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}&FILTER={Uri.EscapeDataString(fesFilter)}"))
            .Should().Contain(name);

        var legacyXyFilter = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            <ogc:Filter xmlns:ogc="http://www.opengis.net/ogc" xmlns:gml="http://www.opengis.net/gml">
              <ogc:BBOX><ogc:PropertyName>shape</ogc:PropertyName>
                <gml:Box srsName="EPSG:3035">
                  <gml:coordinates>{east.Min},{north.Min} {east.Max},{north.Max}</gml:coordinates>
                </gml:Box>
              </ogc:BBOX>
            </ogc:Filter>
            """);
        (await GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=1.0.0&TYPENAME={TypeName}&FILTER={Uri.EscapeDataString(legacyXyFilter)}"))
            .Should().Contain(name);
    }

    [IntegrationTheory]
    [InlineData("EPSG:4326")]
    [InlineData("urn:ogc:def:crs:EPSG::4326")]
    [InlineData("EPSG:4152")]
    [InlineData(null)]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs10, "GetFeature")]
    public async Task GetFeature_Wfs10FilterInGeographicCrs_ReadsTheLongitudeFirst(string? srsName)
    {
        const string name = "longitude-first-filter";
        await InsertLaeaPointAsync("2.0.0", name);
        var srsAttribute = srsName is null ? "" : $" srsName=\"{srsName}\"";

        (await GetAsync(FilterUrl("9.9,51.9 10.1,52.1"))).Should().Contain(name);
        (await GetAsync(FilterUrl("51.9,9.9 52.1,10.1"))).Should().NotContain(name);

        string FilterUrl(string coordinates)
            => $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=1.0.0&TYPENAME={TypeName}&FILTER=" + Uri.EscapeDataString(
                $"""
                <ogc:Filter xmlns:ogc="http://www.opengis.net/ogc" xmlns:gml="http://www.opengis.net/gml"><ogc:BBOX>
                <ogc:PropertyName>shape</ogc:PropertyName>
                <gml:Box{srsAttribute}><gml:coordinates>{coordinates}</gml:coordinates></gml:Box>
                </ogc:BBOX></ogc:Filter>
                """);
    }

    [IntegrationTheory]
    [InlineData(4326)]
    [InlineData(4152)]
    [InlineData(LaeaEuropeSrid)]
    [Operation(Operations.Create, Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs10, "GetFeature")]
    public async Task GetFeature_Wfs10PostedFilter_FindsTheFeatureInTheEastingFirstBox(int srid)
    {
        var (east, north, reach) = srid == LaeaEuropeSrid ? (LaeaEasting, LaeaNorthing, 1000d) : (10d, 52d, 0.1);
        await InsertPointAsync("2.0.0", "in-the-box", PointXml(north, east));
        await InsertPointAsync("2.0.0", "in-the-swapped-box", PointXml(east, north));

        var body = await PostAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            <wfs:GetFeature service="WFS" version="1.0.0" xmlns:wfs="http://www.opengis.net/wfs"
                xmlns:ogc="http://www.opengis.net/ogc" xmlns:gml="http://www.opengis.net/gml">
              <wfs:Query typeName="{TypeName}"><ogc:Filter><ogc:BBOX>
                <ogc:PropertyName>shape</ogc:PropertyName>
                <gml:Box srsName="EPSG:{srid}">
                  <gml:coordinates>{east - reach},{north - reach} {east + reach},{north + reach}</gml:coordinates>
                </gml:Box>
              </ogc:BBOX></ogc:Filter></wfs:Query>
            </wfs:GetFeature>
            """));

        Regex.Matches(body, "in-the-(swapped-)?box").Select(static match => match.Value).Should().Equal("in-the-box");

        string PointXml(double first, double second)
            => string.Create(CultureInfo.InvariantCulture, $"<gml:Point srsName=\"urn:ogc:def:crs:EPSG::{srid}\"><gml:pos>{first} {second}</gml:pos></gml:Point>");
    }

    private Task<string> InsertLaeaPointAsync(string version, string name)
        => InsertPointAsync(version, name, string.Create(
            CultureInfo.InvariantCulture,
            $"<gml:Point srsName=\"{LaeaEuropeUrn}\"><gml:pos>{LaeaNorthing} {LaeaEasting}</gml:pos></gml:Point>"));

    private async Task<string> InsertPointAsync(string version, string name, string pointXml)
    {
        var (wfsNamespace, gmlNamespace) = version == "2.0.0"
            ? ("http://www.opengis.net/wfs/2.0", "http://www.opengis.net/gml/3.2")
            : ("http://www.opengis.net/wfs", "http://www.opengis.net/gml");
        var transaction = $$"""
            <wfs:Transaction service="WFS" version="{{version}}"
                xmlns:wfs="{{wfsNamespace}}" xmlns:gml="{{gmlNamespace}}" xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert>
                <test:{{TypeName}}>
                  <test:name>{{name}}</test:name>
                  <test:shape>
                    {{pointXml}}
                  </test:shape>
                </test:{{TypeName}}>
              </wfs:Insert>
            </wfs:Transaction>
            """;
        var body = await PostAsync(transaction);
        var match = Regex.Match(body, $"\"(?<id>{Regex.Escape(WebAppFixture.TestServiceId + "." + TypeName)}\\.\\d+)\"", RegexOptions.CultureInvariant);
        match.Success.Should().BeTrue(body);
        return match.Groups["id"].Value;
    }

    private async Task<(double First, double Second)> ReadPositionAsync(string resourceId, string srsName)
    {
        var body = await GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}" +
            $"&RESOURCEID={Uri.EscapeDataString(resourceId)}&SRSNAME={Uri.EscapeDataString(srsName)}");
        var match = Regex.Match(body, "<gml:pos[^>]*>(?<pos>[^<]+)</gml:pos>", RegexOptions.CultureInvariant);
        match.Success.Should().BeTrue(body);
        var ordinates = match.Groups["pos"].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => double.Parse(value, CultureInfo.InvariantCulture))
            .ToArray();
        return (ordinates[0], ordinates[1]);
    }

    private async Task<string> PostAsync(string requestXml)
    {
        using var content = new StringContent(requestXml, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private async Task<string> GetAsync(string requestUri)
    {
        var response = await _fixture.Client.GetAsync(requestUri);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}

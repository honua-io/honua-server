// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Records;

// Every metadata encoding of a record carries the service links and a WGS 84 bounding box that the
// GeoJSON record carries, whatever CRS the data is stored in.
[Collection("Database.OgcApiData")]
[Protocol(TestProtocols.OgcApiRecords)]
public sealed class OgcRecordsAccessAndExtentTests : IAsyncLifetime
{
    private static readonly string RecordPath =
        $"/ogc/records/collections/honua-catalog/items/{Uri.EscapeDataString($"layer:pub-layer-{WebAppFixture.TestLayerId}")}";

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    [InlineData("iso19139")]
    [InlineData("iso19115-3")]
    public async Task GetRecord_IsoFormat_CarriesAnOnlineResourceThatAnswers(string format)
    {
        var document = XDocument.Parse(await _fixture.Client.GetStringAsync($"{RecordPath}?f={format}"));

        var urls = document.Descendants().Where(element => element.Name.LocalName == "CI_OnlineResource")
            .Select(resource => resource.Elements().First(element => element.Name.LocalName == "linkage").Value.Trim())
            .ToList();

        urls.Should().NotBeEmpty();
        (await _fixture.Client.GetAsync(new Uri(urls[0]).PathAndQuery)).StatusCode.Should().Be(HttpStatusCode.OK);
        var sections = document.Root!.Elements().Select(element => element.Name.LocalName)
            .Where(name => name is "identificationInfo" or "contentInfo" or "distributionInfo" or "dataQualityInfo" or "resourceLineage")
            .Distinct()
            .ToList();
        sections.Should().StartWith(["identificationInfo", "distributionInfo"], "MD_Metadata orders distributionInfo after identificationInfo");
        document.Descendants().Where(element => element.Name.LocalName == "CI_OnlineResource").First().Elements()
            .Select(element => element.Name.LocalName).Should().StartWith(["linkage", "protocol"]);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    public async Task GetRecord_Dcat_DatasetHasDistributionsAndServiceHasEndpoint()
    {
        var serviceRecord = _fixture.GetCurrentV2GraphSnapshot().Graph.Services[0].Metadata.Name;

        using var dataset = JsonDocument.Parse(await _fixture.Client.GetStringAsync($"{RecordPath}?f=dcat"));
        using var service = JsonDocument.Parse(await _fixture.Client.GetStringAsync(
            $"/ogc/records/collections/honua-catalog/items/{Uri.EscapeDataString($"service:{serviceRecord}")}?f=dcat"));

        dataset.RootElement.GetProperty("dcat:distribution").EnumerateArray()
            .Should().Contain(distribution => distribution.GetProperty("dcat:accessURL").GetProperty("@id").GetString()!
                .Contains("/ogc/features/collections/", StringComparison.Ordinal));
        service.RootElement.GetProperty("dcat:endpointURL").GetProperty("@id").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTheory]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    [InlineData("iso19139")]
    [InlineData("iso19115-3")]
    public async Task GetRecord_ProjectedLayer_IsoCarriesTheGeographicBoundingBoxInDegrees(string format)
    {
        await StoreTestLayerInWebMercatorAsync();

        var document = XDocument.Parse(await _fixture.Client.GetStringAsync($"{RecordPath}?f={format}"));

        var box = document.Descendants().Single(element => element.Name.LocalName == "EX_GeographicBoundingBox");
        box.Elements().Select(element => element.Name.LocalName).Should().Equal(
            "westBoundLongitude", "eastBoundLongitude", "southBoundLatitude", "northBoundLatitude");
        Bound(box, "westBoundLongitude").Should().BeApproximately(-122.42, 0.01);
        Bound(box, "eastBoundLongitude").Should().BeApproximately(-122.35, 0.01);
        Bound(box, "southBoundLatitude").Should().BeApproximately(37.754, 0.01);
        Bound(box, "northBoundLatitude").Should().BeApproximately(37.807, 0.01);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    public async Task GetRecord_ProjectedLayer_DcatCarriesTheSpatialExtent()
    {
        await StoreTestLayerInWebMercatorAsync();

        using var dataset = JsonDocument.Parse(await _fixture.Client.GetStringAsync($"{RecordPath}?f=dcat"));

        dataset.RootElement.GetProperty("dct:spatial").GetRawText().Should().Contain("-122.4");
    }

    private Task StoreTestLayerInWebMercatorAsync()
        => _fixture.UpdateV2ResourceAsync(0, resource => resource with
        {
            Spatial = (resource.Spatial ?? new MetadataV2ObjectSpatial()) with
            {
                SpatialReference = new MetadataV2SpatialReference { Srid = 3857, Crs = "EPSG:3857" },
                Bbox = new MetadataV2Bbox { West = -13627361, South = 4544761, East = -13619886, North = 4552156 },
            },
        });

    private static double Bound(XElement box, string name)
        => double.Parse(
            box.Descendants().First(element => element.Name.LocalName == name).Value,
            CultureInfo.InvariantCulture);
}

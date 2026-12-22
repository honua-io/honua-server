// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wmts;

[Collection("Database")]
[Protocol(TestProtocols.Wmts10)]
public sealed class WmtsTileMatrixSetCatalogTests : IAsyncLifetime
{
    private const string NztmId = "NZTM2000Quad";
    private const string Utm33NorthId = "UTM33NWGS84Quad";
    private static readonly XNamespace WmtsNamespace = "http://www.opengis.net/wmts/1.0";
    private static readonly XNamespace OwsNamespace = "http://www.opengis.net/ows/1.1";

    private readonly WebAppFixture _fixture = new WebAppFixture().OverrideConfiguration(new Dictionary<string, string?>
    {
        ["TileMatrixSets:Catalog:0"] = NztmId,
        ["TileMatrixSets:Catalog:1"] = Utm33NorthId,
    });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // protects=opted-in catalogue grids are declared and linked in WMTS capabilities; fails_when=a catalogue grid is missing from Contents or from a layer's TileMatrixSetLink; no_claim=WMTS tile rendering in those grids
    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task GetCapabilities_CatalogOptIn_DeclaresAndLinksOptedInGrids()
    {
        using var response = await _fixture.Client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wmts?SERVICE=WMTS&REQUEST=GetCapabilities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var contents = XDocument.Parse(await response.Content.ReadAsStringAsync()).Root!.Element(WmtsNamespace + "Contents")!;
        var declared = contents.Elements(WmtsNamespace + "TileMatrixSet")
            .Select(set => set.Element(OwsNamespace + "Identifier")!.Value);
        var linked = contents.Elements(WmtsNamespace + "Layer").First()
            .Elements(WmtsNamespace + "TileMatrixSetLink")
            .Select(link => link.Element(WmtsNamespace + "TileMatrixSet")!.Value);
        declared.Should().Contain([NztmId, Utm33NorthId]);
        linked.Should().Contain([NztmId, Utm33NorthId]);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_LineMixingVerticesWithAndWithoutZ_RefusesTheInsert()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, spatial: new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.LineString,
            PrimaryGeometryField = "shape",
            SupportedCrs = [MetadataV2SpatialReference.Wgs84]
        });

        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:honua="http://honua.io/wfs">
              <wfs:Insert>
                <honua:pub-layer-0>
                  <honua:name>Mixed z line</honua:name>
                  <honua:shape>
                    <gml:LineString srsName="urn:ogc:def:crs:EPSG::4326" srsDimension="2">
                      <gml:pos>37.1 -122.1</gml:pos>
                      <gml:pos srsDimension="3">37.2 -122.2 20.0</gml:pos>
                    </gml:LineString>
                  </honua:shape>
                </honua:pub-layer-0>
              </wfs:Insert>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("InvalidParameterValue");
    }
}

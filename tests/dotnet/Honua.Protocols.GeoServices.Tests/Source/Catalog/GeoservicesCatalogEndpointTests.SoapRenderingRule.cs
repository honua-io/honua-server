// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.Soap;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.Catalog;

public sealed partial class GeoservicesCatalogEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [InterfaceOperation(TestProtocols.ImageServer, "GetImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task PostSoapImageServer_RenderingRule_ReachesTheRasterRenderer()
    {
        var rasterStore = CreateSoapRasterStore();
        var fixture = await _soapRaster.BorrowAsync(rasterStore);

        try
        {
            using var export = await PostRenderedAsync("ExportImage", "Hillshade", SoapPngMimeDataImageType);
            using var pixels = await PostRenderedAsync("GetImage", "Hillshade", string.Empty);
            using var unknownFunction = await PostRenderedAsync("GetImage", "NoSuchFunction", string.Empty);

            export.Be200Ok();
            pixels.Be200Ok();
            unknownFunction.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
            await rasterStore.Received(2).ExportImageAsync(
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Is<RasterQuery>(query => query.Terrain != null && query.Terrain.Value.Method == RasterTerrainMethod.Hillshade),
                Arg.Any<CancellationToken>());
            var block = await ReadSoapResultBlockAsync(pixels);
            block.Should().HaveCount(16 * 8 + (16 * 8 / 8), "a hillshade is one band followed by its mask");
        }
        finally
        {
            await fixture.DisposeAsync();
        }

        Task<HttpResponseMessage> PostRenderedAsync(string operation, string function, string imageType)
            => PostSoapOperationAsync(
                fixture.Client,
                $"/services/{WebAppFixture.TestServiceId}/ImageServer",
                RenderedImageOperation(operation, function, imageType));
    }

    private static string RenderedImageOperation(string operation, string function, string imageType)
        => $"""
            <{operation} xmlns="{GeoServicesSoapNamespaces.Current}">
              <ImageDescription>
                <Extent><XMin>-180</XMin><YMin>-90</YMin><XMax>180</XMax><YMax>90</YMax></Extent>
                <Width>16</Width><Height>8</Height>
                <RenderingRule><Function><FunctionName>{function}</FunctionName></Function></RenderingRule>
              </ImageDescription>
              {imageType}
            </{operation}>
            """;

    private static async Task<byte[]> ReadSoapResultBlockAsync(HttpResponseMessage response)
    {
        var payload = XDocument.Parse(await response.Content.ReadAsStringAsync());
        return Convert.FromBase64String(
            payload.Descendants().Single(element => element.Name.LocalName == "Result").Value);
    }
}

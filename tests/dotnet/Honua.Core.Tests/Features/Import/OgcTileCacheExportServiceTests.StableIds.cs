// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcTileCacheExportServiceTests
{
    private const string CollidingWmtsCapabilities = """
        <Capabilities xmlns="http://www.opengis.net/wmts/1.0" xmlns:ows="http://www.opengis.net/ows/1.1" version="1.0.0">
          <ows:ServiceIdentification><ows:Title>Colliding WMTS</ows:Title></ows:ServiceIdentification>
          <Contents>
            <Layer>
              <ows:Identifier>道路</ows:Identifier>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
            </Layer>
            <Layer>
              <ows:Identifier>河川</ows:Identifier>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
            </Layer>
            <Layer>
              <ows:Identifier>roads:north</ows:Identifier>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
            </Layer>
            <Layer>
              <ows:Identifier>roads_north</ows:Identifier>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
            </Layer>
            <TileMatrixSet>
              <ows:Identifier>WebMercatorQuad</ows:Identifier>
            </TileMatrixSet>
          </Contents>
        </Capabilities>
        """;

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_ScannedWmtsNonAsciiAndPunctuationLayers_ExportsEveryDistinctLayer()
    {
        var handler = new CapabilitiesAndTileHandler(CollidingWmtsCapabilities);
        using var httpClient = new HttpClient(handler);
        var scanner = new OgcServiceMigrationScanner(
            httpClient,
            new NullCrsRegistry(),
            NullLogger<OgcServiceMigrationScanner>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            scanner,
            sink,
            httpClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 0
        });

        result.Success.Should().BeTrue();
        result.TileSetsPlanned.Should().Be(4);
        result.TileSetsExported.Should().Be(4);
        result.TilesPersisted.Should().Be(4);
        result.TileSets.Select(static t => t.LayerIdentifier).Should().BeEquivalentTo(
            ["道路", "河川", "roads:north", "roads_north"]);
        sink.Records.Select(static r => r.TileCacheId).Should().OnlyHaveUniqueItems();
    }

    private sealed class CapabilitiesAndTileHandler(string capabilitiesXml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri?.Query ?? string.Empty;
            if (query.Contains("GetCapabilities", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(capabilitiesXml, Encoding.UTF8, "application/xml")
                });
            }

            byte[] pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            var suffix = Encoding.UTF8.GetBytes($"tile:{request.RequestUri}");
            var payload = new byte[pngSignature.Length + suffix.Length];
            pngSignature.CopyTo(payload, 0);
            suffix.CopyTo(payload, pngSignature.Length);
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") }
                }
            });
        }
    }
}

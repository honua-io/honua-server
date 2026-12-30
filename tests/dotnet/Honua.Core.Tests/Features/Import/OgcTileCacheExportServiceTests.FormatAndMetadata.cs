// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcTileCacheExportServiceTests
{
    internal const string PrefixedMatricesAndStyleWmtsCapabilities = """
        <Capabilities xmlns="http://www.opengis.net/wmts/1.0" xmlns:ows="http://www.opengis.net/ows/1.1" version="1.0.0">
          <ows:ServiceIdentification><ows:Title>Prefixed WMTS</ows:Title></ows:ServiceIdentification>
          <Contents>
            <Layer>
              <ows:Title>Basemap</ows:Title>
              <ows:Identifier>basemap</ows:Identifier>
              <Style><ows:Identifier>alternate</ows:Identifier></Style>
              <Style isDefault="true"><ows:Identifier>generic</ows:Identifier></Style>
              <TileMatrixSetLink><TileMatrixSet>EPSG:3857</TileMatrixSet></TileMatrixSetLink>
            </Layer>
            <TileMatrixSet>
              <ows:Identifier>EPSG:3857</ows:Identifier>
              <ows:SupportedCRS>urn:ogc:def:crs:EPSG::3857</ows:SupportedCRS>
              <WellKnownScaleSet>urn:ogc:def:wkss:OGC:1.0:GoogleMapsCompatible</WellKnownScaleSet>
              <TileMatrix>
                <ows:Identifier>EPSG:3857:0</ows:Identifier>
                <ScaleDenominator>559082264.0287178</ScaleDenominator>
                <MatrixWidth>1</MatrixWidth>
                <MatrixHeight>1</MatrixHeight>
              </TileMatrix>
              <TileMatrix>
                <ows:Identifier>EPSG:3857:1</ows:Identifier>
                <ScaleDenominator>279541132.0143589</ScaleDenominator>
                <MatrixWidth>2</MatrixWidth>
                <MatrixHeight>2</MatrixHeight>
              </TileMatrix>
            </TileMatrixSet>
          </Contents>
        </Capabilities>
        """;

    [UnitTest]
    public async Task ExportAsync_AllAttemptedTilesFail_ReturnsFailureWithErrorMessage()
    {
        var inventory = BuildWebMercatorQuadWmtsInventory();
        var handler = new StatusCodeTileHandler(HttpStatusCode.NotFound);
        using var httpClient = new HttpClient(handler);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            sink,
            httpClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 1
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().NotBeNullOrWhiteSpace();
        result.TilesPersisted.Should().Be(0);
        result.TilesAlreadyPresent.Should().Be(0);
        result.TilesFailed.Should().Be(5);
        sink.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ExportAsync_SinkRejectsEveryTileWrite_ReturnsFailureWithErrorMessage()
    {
        var inventory = BuildWebMercatorQuadWmtsInventory();
        var handler = new CountingTileHandler();
        using var httpClient = new HttpClient(handler);
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            new FailingWriteTileCacheSink(),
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

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().NotBeNullOrWhiteSpace();
        result.TilesPersisted.Should().Be(0);
        result.TilesFailed.Should().Be(1);
    }

    [UnitTest]
    public async Task ExportAsync_JpegPayloadWhenPngRequested_StoresDetectedJpegContentType()
    {
        var inventory = BuildWebMercatorQuadWmtsInventory();
        byte[] jpegPayload = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F'];
        var handler = new FixedResponseTileHandler("image/jpeg", jpegPayload);
        using var httpClient = new HttpClient(handler);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            sink,
            httpClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            TileFormat = "image/png",
            MinZoom = 0,
            MaxZoom = 0
        });

        result.Success.Should().BeTrue();
        result.TilesPersisted.Should().Be(1);
        sink.Records.Should().ContainSingle().Which.ContentType.Should().Be("image/jpeg");
    }

    [UnitTest]
    public async Task ExportAsync_ScannedWmtsWithPrefixedMatricesAndCustomDefaultStyle_EmitsMatrixIdsAndDefaultStyle()
    {
        using var capabilitiesHandler = new StaticXmlHandler(PrefixedMatricesAndStyleWmtsCapabilities);
        using var capabilitiesClient = new HttpClient(capabilitiesHandler, disposeHandler: false);
        var scanner = CreateTestScanner(capabilitiesClient);

        var tileHandler = new CountingTileHandler();
        using var tileClient = new HttpClient(tileHandler);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            scanner,
            sink,
            tileClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 1
        });

        result.Success.Should().BeTrue();
        result.TileSetsExported.Should().Be(1);
        result.TilesPersisted.Should().Be(5);
        tileHandler.RequestUris.Should().HaveCount(5);

        var parsedQueries = tileHandler.RequestUris.Select(uri => ParseQueryPairs(uri.Query)).ToArray();
        parsedQueries.Should().OnlyContain(query => query["style"] == "generic");
        parsedQueries.Count(query => query["tilematrix"] == "EPSG:3857:0").Should().Be(1);
        parsedQueries.Count(query => query["tilematrix"] == "EPSG:3857:1").Should().Be(4);
    }

    [UnitTest]
    public async Task ExportAsync_ResourceUrlWithCapturedMatrixIdsAndDefaultStyle_EmitsMatrixIdsAndStyle()
    {
        var inventory = BuildCapturedMatrixResourceUrlInventory();
        var handler = new CountingTileHandler();
        using var httpClient = new HttpClient(handler);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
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
        result.TilesPersisted.Should().Be(1);
        var uri = handler.RequestUris.Should().ContainSingle().Subject;
        uri.AbsolutePath.Should().Be("/rest/generic/EPSG%3A3857/EPSG%3A3857%3A0/0/0.png");
    }

    [UnitTest]
    public async Task ExportAsync_MissingZoomMatrixInDryRun_MarksTileSetManualReview()
    {
        var inventory = BuildCapturedMatrixResourceUrlInventory();
        var handler = new CountingTileHandler();
        using var httpClient = new HttpClient(handler);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            sink,
            httpClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            DryRun = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 1
        });

        result.Success.Should().BeTrue();
        result.TilesFailed.Should().Be(4);
        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        tileSet.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed);
        tileSet.Warnings.Should().ContainSingle().Which.Should().Contain("zoom level 1");
    }

    [UnitTest]
    public async Task ExportAsync_MissingZoomMatrixInApplyMode_MarksTileSetManualReview()
    {
        var inventory = BuildCapturedMatrixResourceUrlInventory();
        var handler = new CountingTileHandler();
        using var httpClient = new HttpClient(handler);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            sink,
            httpClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 1
        });

        result.Success.Should().BeTrue();
        result.TilesPersisted.Should().Be(1);
        result.TilesFailed.Should().Be(4);
        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        tileSet.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed);
        tileSet.Warnings.Should().ContainSingle().Which.Should().Contain("zoom level 1");
    }

    internal static OgcServiceMigrationScanner CreateTestScanner(HttpClient httpClient)
        => new(
            httpClient,
            new StubCrsRegistry(),
            NullLogger<OgcServiceMigrationScanner>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

    private static MigrationSourceInventoryArtifact BuildCapturedMatrixResourceUrlInventory()
    {
        var baseInventory = WithResourceUrl(
            BuildWmtsInventory("EPSG:3857", "tile-matrix-set:epsg-3857"),
            "https://wmts.example.test/rest/{Style}/{TileMatrixSet}/{TileMatrix}/{TileRow}/{TileCol}.png");

        return baseInventory with
        {
            Styles =
            [
                new MigrationInventoryStyle
                {
                    Id = "style:basemap:generic",
                    ContainerId = "service:wmts",
                    Kind = "wmts-style",
                    Name = "generic",
                    Format = "WMTS",
                    ResourceIds = [$"wmts-layer:{LayerId}"],
                    Metadata = new Dictionary<string, string> { ["isDefault"] = "true" },
                    Compatibility = Partial("WMTS style captured.", ImportCompatibilityCodes.OgcWmtsTileOnlySource)
                }
            ],
            ExternalDependencies = baseInventory.ExternalDependencies
                .Select(dep => dep.Kind == "tile-matrix-set"
                    ? dep with
                    {
                        Metadata = new Dictionary<string, string>
                        {
                            ["wellKnownScaleSet"] = "urn:ogc:def:wkss:OGC:1.0:GoogleMapsCompatible",
                            ["tileMatrixCount"] = "1",
                            ["tileMatrixZoomZeroColumns"] = "1",
                            ["tileMatrix.0"] = "EPSG:3857:0"
                        }
                    }
                    : dep)
                .ToArray()
        };
    }

    private sealed class StatusCodeTileHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(statusCode)
            {
                Content = new StringContent("tile missing", Encoding.UTF8, "text/plain")
            });
    }

    internal sealed class StaticXmlHandler(string xml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            });
    }

    private sealed class FailingWriteTileCacheSink : IOgcTileCacheSink
    {
        public Task<string> EnsureTileCacheAsync(OgcTileCacheDescriptor descriptor, CancellationToken cancellationToken = default)
            => Task.FromResult($"tilecache:{descriptor.LayerIdentifier}:{descriptor.TileMatrixSetIdentifier}");

        public Task<OgcTileCacheWriteStatus> WriteTileAsync(OgcTileCacheRecord record, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated tile sink write refusal.");

        public Task<OgcTileCacheReplacement> ReplaceCacheAsync(
            OgcTileCacheDescriptor descriptor,
            IAsyncEnumerable<Honua.Core.Features.TileCachePackage.Domain.TileCachePackageTile> tiles,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StubCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcTileCacheExportServiceTests
{
    [UnitTest]
    public async Task ExportAsync_KvpFallbackWithServiceUrlQueryParams_PreservesExistingQueryParameters()
    {
        var inventory = BuildWebMercatorQuadWmtsInventory();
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
            ServiceUrl = "https://wmts.example.test/wmts?map=/data/world.map&api_key=test-key&request=GetCapabilities",
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 0
        });

        result.Success.Should().BeTrue();
        result.TilesPersisted.Should().Be(1);

        var requestUri = handler.RequestUris.Should().ContainSingle().Subject;
        var query = ParseQueryPairs(requestUri.Query);
        query.Should().ContainKey("map").WhoseValue.Should().Be("/data/world.map");
        query.Should().ContainKey("api_key").WhoseValue.Should().Be("test-key");
        query.Should().ContainKey("request").WhoseValue.Should().Be("GetTile");
        query.Should().ContainKey("service").WhoseValue.Should().Be("WMTS");
        query.Should().ContainKey("layer").WhoseValue.Should().Be(LayerId);
        query.Should().ContainKey("tilematrixset").WhoseValue.Should().Be(TileMatrixSetId);
        query.Should().ContainKey("tilematrix").WhoseValue.Should().Be("0");

        var storedTile = sink.Records.Should().ContainSingle().Subject;
        storedTile.SourceUrl.Should().NotContain("api_key");
        storedTile.SourceUrl.Should().NotContain("?");
    }

    [UnitTest]
    public async Task ExportAsync_DisallowedResourceUrlHost_DoesNotEnsureTileCacheRow()
    {
        var inventory = WithResourceUrl(
            BuildWebMercatorQuadWmtsInventory(),
            "https://blocked.example.net/tiles/{TileMatrix}/{TileCol}/{TileRow}.png");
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
            AllowUnsafeLocalUrls = false,
            AllowedServiceHostSuffixes = ["wmts.example.test"],
            MinZoom = 0,
            MaxZoom = 0
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().NotBeNullOrWhiteSpace();
        sink.EnsureCalls.Should().Be(0);
        sink.Records.Should().BeEmpty();
        handler.RequestUris.Should().BeEmpty();

        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.TargetTileCacheId.Should().BeNull();
        tileSet.Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        tileSet.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed);
        tileSet.Warnings.Should().ContainSingle().Which.Should().Contain("blocked.example.net");
    }

    private static Dictionary<string, string> ParseQueryPairs(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            var key = separator < 0 ? Uri.UnescapeDataString(part) : Uri.UnescapeDataString(part[..separator]);
            var value = separator < 0 ? string.Empty : Uri.UnescapeDataString(part[(separator + 1)..]);
            result[key] = value;
        }

        return result;
    }
}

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
    private static readonly string[] MultiLayerMatrixSetIds =
        ["tile-matrix-set:webmercatorquad", "tile-matrix-set:worldcrs84quad"];

    [UnitTest]
    public async Task ExportAsync_LayerAndTileMatrixSetFilters_MatchRawWmtsIdentifiers()
    {
        var inventory = BuildMultiLayerWmtsInventory();
        using var handler = new CountingTileHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            sink,
            httpClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            LayerIdentifiers = ["topp:states"],
            TileMatrixSetIdentifiers = ["WebMercatorQuad"],
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 0
        });

        result.Success.Should().BeTrue();
        result.TileSetsPlanned.Should().Be(1);
        result.TileSetsExported.Should().Be(1);
        result.TilesPersisted.Should().Be(1);
        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.LayerIdentifier.Should().Be("topp:states");
        tileSet.TileMatrixSetIdentifier.Should().Be("WebMercatorQuad");
        handler.RequestUris.Should().ContainSingle()
            .Which.Query.Should().Contain("layer=topp%3Astates")
            .And.Contain("tilematrixset=WebMercatorQuad");
        sink.Records.Should().ContainSingle()
            .Which.TileCacheId.Should().Be("tilecache:topp:states:WebMercatorQuad");
    }

    [UnitTest]
    public async Task ExportAsync_LayerAndTileMatrixSetFilters_ContinueToMatchSyntheticInventoryIds()
    {
        var inventory = BuildMultiLayerWmtsInventory();
        using var handler = new CountingTileHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            sink,
            httpClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            LayerIdentifiers = ["wmts-layer:topp-states"],
            TileMatrixSetIdentifiers = ["tile-matrix-set:worldcrs84quad"],
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 0
        });

        result.Success.Should().BeTrue();
        result.TileSetsPlanned.Should().Be(1);
        result.TileSetsExported.Should().Be(1);
        result.TilesPersisted.Should().Be(2);
        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.LayerIdentifier.Should().Be("topp:states");
        tileSet.TileMatrixSetIdentifier.Should().Be("WorldCRS84Quad");
        handler.RequestUris.Should().HaveCount(2);
        handler.RequestUris.Should().OnlyContain(uri =>
            uri.Query.Contains("layer=topp%3Astates", StringComparison.Ordinal) &&
            uri.Query.Contains("tilematrixset=WorldCRS84Quad", StringComparison.Ordinal));
        sink.Records.Should().HaveCount(2);
        sink.Records.Should().OnlyContain(record =>
            string.Equals(record.TileCacheId, "tilecache:topp:states:WorldCRS84Quad", StringComparison.Ordinal));
    }

    private static MigrationSourceInventoryArtifact BuildMultiLayerWmtsInventory()
    {
        var resources = new[]
        {
            BuildWmtsLayerResource("wmts-layer:topp-states", "topp:states", "States"),
            BuildWmtsLayerResource($"wmts-layer:{LayerId}", LayerId, "Basemap")
        };

        var dependencies = new[]
        {
            BuildTileMatrixSetDependency("tile-matrix-set:webmercatorquad", "WebMercatorQuad"),
            BuildTileMatrixSetDependency("tile-matrix-set:worldcrs84quad", "WorldCRS84Quad")
        };

        var baseInventory = BuildWebMercatorQuadWmtsInventory();
        return baseInventory with
        {
            Summary = new MigrationInventorySummary
            {
                ContainerCount = baseInventory.Containers.Length,
                ResourceCount = resources.Length,
                ExternalDependencyCount = dependencies.Length
            },
            Resources = resources,
            ExternalDependencies = dependencies
        };
    }

    private static MigrationInventoryResource BuildWmtsLayerResource(string id, string name, string title) => new()
    {
        Id = id,
        ContainerId = "service:wmts",
        Kind = "tile-layer",
        Name = name,
        Title = title,
        Capabilities = ["wmts:GetCapabilities", "wmts:GetTile"],
        ExternalDependencyIds = MultiLayerMatrixSetIds,
        Compatibility = new MigrationCompatibilityAssessment
        {
            Level = "incompatible",
            Code = ImportCompatibilityCodes.OgcWmtsTileOnlySource,
            Reason = "WMTS exposes pre-rendered tiles."
        }
    };

    private static MigrationExternalDependency BuildTileMatrixSetDependency(string id, string name) => new()
    {
        Id = id,
        ContainerId = "service:wmts",
        Kind = "tile-matrix-set",
        Name = name,
        DependencyType = "WMTS TileMatrixSet",
        Compatibility = Partial("Tile matrix set captured.", ImportCompatibilityCodes.OgcWmtsTileOnlySource)
    };
}

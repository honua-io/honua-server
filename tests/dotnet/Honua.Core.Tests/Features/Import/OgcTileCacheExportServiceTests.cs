// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed class OgcTileCacheExportServiceTests
{
    private const string ServiceUrl = "https://wmts.example.test/wmts";
    private const string LayerId = "basemap";
    private const string TileMatrixSetId = "WebMercatorQuad";

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_AutomatedTileSet_DeterministicallyFetchesAndPersistsTiles()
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
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 1
        });

        result.Success.Should().BeTrue();
        result.WasDryRun.Should().BeFalse();
        result.TileSetsPlanned.Should().Be(1);
        result.TileSetsExported.Should().Be(1);
        result.TileSetsSkipped.Should().Be(0);
        // Zoom 0: 1 tile, Zoom 1: 4 tiles, total 5 tiles.
        result.TilesPersisted.Should().Be(5);
        result.TilesAlreadyPresent.Should().Be(0);
        result.TilesFailed.Should().Be(0);

        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.LayerIdentifier.Should().Be(LayerId);
        tileSet.TileMatrixSetIdentifier.Should().Be(TileMatrixSetId);
        tileSet.Classification.Should().Be(MigrationFidelityAutomationStatuses.Automated);
        tileSet.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileCacheExported);
        tileSet.TargetTileCacheId.Should().NotBeNullOrWhiteSpace();

        handler.RequestUris.Should().HaveCount(5);
        sink.Records.Should().HaveCount(5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_WorldCrs84QuadTileSet_ExportsBothHemispheres()
    {
        var inventory = BuildWmtsInventory("WorldCRS84Quad", "tile-matrix-set:worldcrs84quad");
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

        result.TileSetsExported.Should().Be(1);
        // Zoom 0: 2 columns x 1 row, zoom 1: 4 columns x 2 rows.
        result.TilesPersisted.Should().Be(10);
        sink.Records.Where(record => record.Z == 0).Select(record => record.X).Should().BeEquivalentTo([0, 1]);
        sink.Records.Where(record => record.Z == 1).Max(record => record.X).Should().Be(3);
        sink.Records.Where(record => record.Z == 1).Max(record => record.Y).Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_DryRun_DoesNotFetchTilesOrWriteSink()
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
            ServiceUrl = ServiceUrl,
            DryRun = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 1
        });

        result.Success.Should().BeTrue();
        result.WasDryRun.Should().BeTrue();
        result.TilesPersisted.Should().Be(0);
        result.TilesFailed.Should().Be(0);
        handler.RequestUris.Should().BeEmpty();
        sink.Records.Should().BeEmpty();
        sink.EnsureCalls.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_RerunWithSameSink_IsIdempotent()
    {
        var inventory = BuildWebMercatorQuadWmtsInventory();
        var sink = new InMemoryTileCacheSink();

        var firstHandler = new CountingTileHandler();
        using (var firstClient = new HttpClient(firstHandler))
        {
            var first = new OgcTileCacheExportService(
                new InMemoryScanner(inventory),
                sink,
                firstClient,
                NullLogger<OgcTileCacheExportService>.Instance);
            var firstResult = await first.ExportAsync(new OgcTileCacheExportRequest
            {
                ServiceUrl = ServiceUrl,
                ApplyMode = true,
                AllowUnsafeLocalUrls = true,
                MinZoom = 0,
                MaxZoom = 0
            });
            firstResult.TilesPersisted.Should().Be(1);
            firstResult.TilesAlreadyPresent.Should().Be(0);
        }

        var secondHandler = new CountingTileHandler();
        using var secondClient = new HttpClient(secondHandler);
        var second = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            sink,
            secondClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var secondResult = await second.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 0
        });

        secondResult.Success.Should().BeTrue();
        secondResult.TilesPersisted.Should().Be(0, "the sink already holds the tile");
        secondResult.TilesAlreadyPresent.Should().Be(1);
        secondHandler.RequestUris.Should().HaveCount(1, "rerun still fetches the tile body, but the sink rejects the duplicate write");
        sink.Records.Should().HaveCount(1, "no duplicate row should be created on rerun");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_RequestedZoomBeyondSafetyThreshold_ReclassifiesAsManualReview()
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
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = OgcTileCacheExportSafetyLimits.MaxAutomatedZoomLevel + 1
        });

        result.Success.Should().BeTrue();
        result.TileSetsPlanned.Should().Be(1);
        result.TileSetsExported.Should().Be(0);
        result.TileSetsSkipped.Should().Be(1);
        result.TilesPersisted.Should().Be(0);
        handler.RequestUris.Should().BeEmpty();

        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        tileSet.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileCacheZoomThresholdExceeded);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_NonTrivialTileMatrixSet_IsSkippedAsManualReview()
    {
        var inventory = BuildCustomGridWmtsInventory();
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
        result.TileSetsPlanned.Should().Be(1);
        result.TileSetsSkipped.Should().Be(1);
        result.TilesPersisted.Should().Be(0);
        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        tileSet.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileCacheSkippedManualReview);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_TileFetchFailure_PropagatesAsTileSetWarning()
    {
        var inventory = BuildWebMercatorQuadWmtsInventory();
        var handler = new FailingTileHandler();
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
        result.TilesPersisted.Should().Be(0);
        result.TilesFailed.Should().Be(1);
        var tileSet = result.TileSets.Should().ContainSingle().Subject;
        tileSet.Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        tileSet.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed);
        tileSet.Warnings.Should().NotBeEmpty();
        sink.Records.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_ScannerFailure_ReturnsFailureResult()
    {
        var handler = new CountingTileHandler();
        using var httpClient = new HttpClient(handler);
        var sink = new InMemoryTileCacheSink();
        var service = new OgcTileCacheExportService(
            new ThrowingScanner(),
            sink,
            httpClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("scan WMTS source");
        handler.RequestUris.Should().BeEmpty();
        sink.Records.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ExportAsync_NonWmtsInventory_ReturnsFailureResult()
    {
        var inventory = BuildWebMercatorQuadWmtsInventory() with { SourceKind = "ogc-wfs" };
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
            AllowUnsafeLocalUrls = true
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("WMTS endpoint");
    }

    [UnitTest]
    public async Task ExportAsync_MatrixHostOutsideAllowlist_DoesNotFetchThatLevel()
    {
        var inventory = WithResourceUrl(BuildWebMercatorQuadWmtsInventory(), "https://{TileMatrix}.example/tiles/{TileCol}/{TileRow}.png");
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
            AllowedServiceHostSuffixes = ["0.example"],
            MinZoom = 0,
            MaxZoom = 1
        });

        handler.RequestUris.Should().ContainSingle();
        handler.RequestUris[0].Host.Should().Be("0.example");
        result.TilesPersisted.Should().Be(1);
        result.TilesFailed.Should().Be(4);
        result.TileSets.Should().ContainSingle().Which.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed);
    }

    [UnitTest]
    public async Task ExportAsync_RootRelativeResourceUrl_FallsBackToServiceGetTile()
    {
        var inventory = WithResourceUrl(BuildWebMercatorQuadWmtsInventory(), "/wmts/{TileMatrix}/{TileCol}/{TileRow}.png");
        using var handler = new CountingTileHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            new InMemoryTileCacheSink(),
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

        result.TilesPersisted.Should().Be(1);
        handler.RequestUris.Should().ContainSingle().Which.AbsoluteUri.Should()
            .StartWith("https://wmts.example.test/wmts?service=WMTS&version=1.0.0&request=GetTile");
    }

    private const string WmtsResourceUrlCapabilitiesXml = """
        <Capabilities xmlns="http://www.opengis.net/wmts/1.0" xmlns:ows="http://www.opengis.net/ows/1.1" version="1.0.0">
          <ows:ServiceIdentification><ows:Title>Reference WMTS</ows:Title></ows:ServiceIdentification>
          <Contents>
            <Layer>
              <ows:Title>States</ows:Title>
              <ows:Identifier>topp:states</ows:Identifier>
              <Style><ows:Identifier>default</ows:Identifier></Style>
              <ResourceURL format="image/png" resourceType="tile" template="https://tiles.example.test/wmts/{TileMatrixSet}/{TileMatrix}/{TileRow}/{TileCol}.png?style={Style}&amp;layer={Layer}&amp;token=secret" />
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
            </Layer>
            <TileMatrixSet><ows:Identifier>WebMercatorQuad</ows:Identifier></TileMatrixSet>
          </Contents>
        </Capabilities>
        """;

    [UnitTest]
    public async Task ExportAsync_ScannedWmtsResourceUrlTemplate_ExpandsPlaceholdersIntoTileUris()
    {
        using var capabilitiesHandler = new FixedXmlHandler(WmtsResourceUrlCapabilitiesXml);
        using var capabilitiesClient = new HttpClient(capabilitiesHandler, disposeHandler: false);
        var scanner = new OgcServiceMigrationScanner(
            capabilitiesClient,
            new NullCrsRegistry(),
            NullLogger<OgcServiceMigrationScanner>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        using var tileHandler = new CountingTileHandler();
        using var tileClient = new HttpClient(tileHandler, disposeHandler: false);
        var service = new OgcTileCacheExportService(
            scanner,
            new InMemoryTileCacheSink(),
            tileClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = "https://tiles.example.test/wmts",
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 0
        });

        result.Success.Should().BeTrue();
        result.TilesPersisted.Should().Be(1);
        tileHandler.RequestUris.Should().ContainSingle().Which.AbsoluteUri.Should()
            .Be("https://tiles.example.test/wmts/WebMercatorQuad/0/0/0.png?layer=topp%3Astates&style=default");
    }

    [UnitTest]
    public async Task ExportAsync_PercentEncodedResourceUrlTemplate_ExpandsPlaceholdersAndEscapesValues()
    {
        var inventory = WithResourceUrl(
            BuildWebMercatorQuadWmtsInventory(),
            "https://tiles.example.test/wmts/%7BTileMatrixSet%7D/%7BTileMatrix%7D/%7BTileRow%7D/%7BTileCol%7D.png?style=%7BStyle%7D&layer=%7BLayer%7D");
        using var tileHandler = new CountingTileHandler();
        using var tileClient = new HttpClient(tileHandler, disposeHandler: false);
        var service = new OgcTileCacheExportService(
            new InMemoryScanner(inventory),
            new InMemoryTileCacheSink(),
            tileClient,
            NullLogger<OgcTileCacheExportService>.Instance);

        var result = await service.ExportAsync(new OgcTileCacheExportRequest
        {
            ServiceUrl = ServiceUrl,
            StyleIdentifier = "blue sky",
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            MinZoom = 0,
            MaxZoom = 0
        });

        result.Success.Should().BeTrue();
        result.TilesPersisted.Should().Be(1);
        tileHandler.RequestUris.Should().ContainSingle().Which.AbsoluteUri.Should()
            .Be("https://tiles.example.test/wmts/WebMercatorQuad/0/0/0.png?style=blue%20sky&layer=basemap");
    }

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
    }

    private static MigrationSourceInventoryArtifact WithResourceUrl(MigrationSourceInventoryArtifact inventory, string template) =>
        inventory with
        {
            ExternalDependencies =
            [
                .. inventory.ExternalDependencies,
                new MigrationExternalDependency
                {
                    Id = "resource-url:matrix-host",
                    ContainerId = "service:wmts",
                    ResourceId = $"wmts-layer:{LayerId}",
                    Kind = "ogc-endpoint",
                    Name = "ResourceURL",
                    Address = template,
                    Metadata = new Dictionary<string, string>
                    {
                        ["operation"] = "ResourceURL",
                        ["format"] = "image/png"
                    },
                    Compatibility = Partial(
                        "ResourceURL template captured.",
                        ImportCompatibilityCodes.OgcWmtsTileOnlySource)
                }
            ]
        };

    private static MigrationSourceInventoryArtifact BuildWebMercatorQuadWmtsInventory() =>
        BuildWmtsInventory(TileMatrixSetId, "tile-matrix-set:webmercatorquad");

    private static MigrationSourceInventoryArtifact BuildCustomGridWmtsInventory() =>
        BuildWmtsInventory("CustomGrid", "tile-matrix-set:custom-grid");

    private static readonly string[] MultiLayerMatrixSetIds =
        ["tile-matrix-set:webmercatorquad", "tile-matrix-set:worldcrs84quad"];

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

    private static MigrationSourceInventoryArtifact BuildWmtsInventory(string tileMatrixName, string tileMatrixIdValue)
    {
        const string containerId = "service:wmts";

        var resources = new[]
        {
            new MigrationInventoryResource
            {
                Id = $"wmts-layer:{LayerId}",
                ContainerId = containerId,
                Kind = "tile-layer",
                Name = LayerId,
                Title = "Basemap",
                Capabilities = ["wmts:GetCapabilities", "wmts:GetTile"],
                ExternalDependencyIds = [tileMatrixIdValue],
                Compatibility = new MigrationCompatibilityAssessment
                {
                    Level = "incompatible",
                    Code = ImportCompatibilityCodes.OgcWmtsTileOnlySource,
                    Reason = "WMTS exposes pre-rendered tiles."
                }
            }
        };

        var dependencies = new[]
        {
            new MigrationExternalDependency
            {
                Id = tileMatrixIdValue,
                ContainerId = containerId,
                Kind = "tile-matrix-set",
                Name = tileMatrixName,
                DependencyType = "WMTS TileMatrixSet",
                Compatibility = Partial("Tile matrix set captured.", ImportCompatibilityCodes.OgcWmtsTileOnlySource)
            }
        };

        var containers = new[]
        {
            new MigrationInventoryContainer
            {
                Id = containerId,
                Kind = "ogc-service",
                Name = "WMTS",
                Title = "Reference WMTS",
                IsDefault = true,
                Compatibility = Partial("Container captured.", ImportCompatibilityCodes.ManualReview)
            }
        };

        return new MigrationSourceInventoryArtifact
        {
            SourceKind = "ogc-wmts",
            Source = new MigrationSourceIdentity
            {
                DisplayName = "Reference WMTS",
                BaseUrl = ServiceUrl,
                Product = "OGC WMTS",
                Version = "1.0.0",
                ServiceType = "WMTS"
            },
            AuthPosture = new MigrationInventoryAuthPosture { Mode = "anonymous" },
            ScanCompleteness = new MigrationInventoryCompleteness { Status = "complete" },
            Summary = new MigrationInventorySummary
            {
                ContainerCount = containers.Length,
                ResourceCount = resources.Length,
                ExternalDependencyCount = dependencies.Length
            },
            OverallCompatibility = Partial("Render-only source captured.", ImportCompatibilityCodes.ManualReview),
            Containers = containers,
            Resources = resources,
            ExternalDependencies = dependencies
        };
    }

    private static MigrationCompatibilityAssessment Partial(string reason, string code) => new()
    {
        Level = "partial",
        Code = code,
        Reason = reason
    };

    private sealed class InMemoryScanner(MigrationSourceInventoryArtifact inventory) : IOgcServiceMigrationScanner
    {
        public Task<MigrationSourceInventoryArtifact> ScanSourceAsync(
            OgcServiceScanRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(inventory);
    }

    private sealed class ThrowingScanner : IOgcServiceMigrationScanner
    {
        public Task<MigrationSourceInventoryArtifact> ScanSourceAsync(
            OgcServiceScanRequest request,
            CancellationToken cancellationToken = default)
            => throw new HttpRequestException("simulated WMTS capabilities outage");
    }

    private sealed class FixedXmlHandler(string xml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            });
    }

    private sealed class NullCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }

    private sealed class CountingTileHandler : HttpMessageHandler
    {
        public List<Uri> RequestUris { get; } = [];

        // Response ownership transfers to the caller via the return value
        // (HttpClient's pipeline disposes it); nothing leaks here.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            byte[] pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            var suffix = Encoding.UTF8.GetBytes($"tile:{request.RequestUri}");
            var payload = new byte[pngSignature.Length + suffix.Length];
            pngSignature.CopyTo(payload, 0);
            suffix.CopyTo(payload, pngSignature.Length);
            return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") }
                }
            });
        }
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("text/xml", "<ServiceExceptionReport/>")]
    [InlineData("text/html", "<html>error</html>")]
    [InlineData("image/png", "not-a-png-body")]
    public async Task ExportAsync_Http200ErrorOrNonImageBody_RejectsAndCountsFailure(string contentType, string body)
    {
        var inventory = BuildWebMercatorQuadWmtsInventory();
        var handler = new FixedResponseTileHandler(contentType, Encoding.UTF8.GetBytes(body));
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

        result.TilesPersisted.Should().Be(0);
        result.TilesFailed.Should().Be(1);
        sink.Records.Should().BeEmpty();
        result.TileSets.Single().Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
    }

    private sealed class FixedResponseTileHandler(string mediaType, byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType) }
                }
            });
    }

    private sealed class FailingTileHandler : HttpMessageHandler
    {
        // Response ownership transfers to the caller via the return value
        // (HttpClient's pipeline disposes it); nothing leaks here.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("upstream error", Encoding.UTF8, "text/plain")
            });
    }

    private sealed class InMemoryTileCacheSink : IOgcTileCacheSink
    {
        private readonly ConcurrentDictionary<string, byte> _present = new(StringComparer.Ordinal);

        public List<OgcTileCacheRecord> Records { get; } = [];

        public int EnsureCalls { get; private set; }

        public Task<string> EnsureTileCacheAsync(OgcTileCacheDescriptor descriptor, CancellationToken cancellationToken = default)
        {
            EnsureCalls++;
            return Task.FromResult($"tilecache:{descriptor.LayerIdentifier}:{descriptor.TileMatrixSetIdentifier}");
        }

        public Task<OgcTileCacheWriteStatus> WriteTileAsync(OgcTileCacheRecord record, CancellationToken cancellationToken = default)
        {
            var key = $"{record.TileCacheId}|{record.Z}|{record.X}|{record.Y}";
            if (_present.TryAdd(key, 0))
            {
                Records.Add(record);
                return Task.FromResult(OgcTileCacheWriteStatus.Inserted);
            }

            return Task.FromResult(OgcTileCacheWriteStatus.AlreadyPresent);
        }

        public Task<OgcTileCacheReplacement> ReplaceCacheAsync(
            OgcTileCacheDescriptor descriptor,
            IAsyncEnumerable<Honua.Core.Features.TileCachePackage.Domain.TileCachePackageTile> tiles,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("An export never replaces a cache.");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcWmsWmtsMigrationPlannerTests
{
    private const string NonPowerOfTwoWmtsCapabilities = """
        <Capabilities xmlns="http://www.opengis.net/wmts/1.0" xmlns:ows="http://www.opengis.net/ows/1.1" version="1.0.0">
          <ows:ServiceIdentification><ows:Title>Non-Standard WMTS</ows:Title></ows:ServiceIdentification>
          <Contents>
            <Layer>
              <ows:Identifier>basemap</ows:Identifier>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
            </Layer>
            <TileMatrixSet>
              <ows:Identifier>WebMercatorQuad</ows:Identifier>
              <TileMatrix>
                <ows:Identifier>0</ows:Identifier>
                <ScaleDenominator>1000000</ScaleDenominator>
                <MatrixWidth>3</MatrixWidth>
                <MatrixHeight>2</MatrixHeight>
              </TileMatrix>
            </TileMatrixSet>
          </Contents>
        </Capabilities>
        """;

    [UnitTest]
    public void WmtsPlanner_Epsg3857WithoutScaleSetOrTileMatrices_IsClassifiedManualReview()
    {
        var inventory = CreateWmtsInventory("EPSG:3857", "tile-matrix-set:epsg-3857");

        var result = OgcWmtsMigrationPlanner.Plan(inventory, WmtsContainerId);

        var entry = result.Entries.Should().ContainSingle(item =>
                item.Category == "tile-set" &&
                item.SourceId == "tile-matrix-set:epsg-3857")
            .Subject;
        entry.AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        entry.Code.Should().Be(ImportCompatibilityCodes.OgcWmtsTileMatrixManualReview);
    }

    [UnitTest]
    public async Task WmtsPlanner_ScannedEpsg3857WithPrefixedMatricesAndDefaultStyle_IsClassifiedAutomated()
    {
        var inventory = await ScanWmtsCapabilitiesAsync(
            OgcTileCacheExportServiceTests.PrefixedMatricesAndStyleWmtsCapabilities);

        var tms = inventory.ExternalDependencies.Should().ContainSingle(d => d.Kind == "tile-matrix-set").Subject;
        tms.Metadata.Should().ContainKey("tileMatrix.0").WhoseValue.Should().Be("EPSG:3857:0");
        tms.Metadata.Should().ContainKey("tileMatrix.1").WhoseValue.Should().Be("EPSG:3857:1");
        inventory.Styles.Should().ContainSingle(s => s.Name == "generic")
            .Which.Metadata.Should().ContainKey("isDefault").WhoseValue.Should().Be("true");

        var plan = OgcWmtsMigrationPlanner.Plan(inventory, WmtsContainerId);
        plan.Entries.Should().ContainSingle(e => e.Category == "tile-set" && e.Name == "EPSG:3857")
            .Which.AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.Automated);
        plan.Entries.Should().ContainSingle(e => e.Category == "layer-metadata" && e.Name == "basemap")
            .Which.Metadata.Should().ContainKey("defaultStyle").WhoseValue.Should().Be("generic");
    }

    [UnitTest]
    public async Task WmtsPlanner_ScannedNonPowerOfTwoGrid_IsClassifiedManualReview()
    {
        var inventory = await ScanWmtsCapabilitiesAsync(NonPowerOfTwoWmtsCapabilities);

        var plan = OgcWmtsMigrationPlanner.Plan(inventory, WmtsContainerId);
        plan.Entries.Should().ContainSingle(e => e.Category == "tile-set" && e.Name == "WebMercatorQuad")
            .Which.AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
    }

    private static async Task<MigrationSourceInventoryArtifact> ScanWmtsCapabilitiesAsync(string xml)
    {
        using var handler = new OgcTileCacheExportServiceTests.StaticXmlHandler(xml);
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        var scanner = OgcTileCacheExportServiceTests.CreateTestScanner(httpClient);

        return await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WMTS",
            ServiceUrl = "https://wmts.example.test/wmts",
            Version = "1.0.0",
            TimeoutSeconds = 10
        });
    }
}

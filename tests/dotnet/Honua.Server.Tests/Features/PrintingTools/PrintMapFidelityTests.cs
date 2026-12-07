// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.PrintingTools;
using Honua.Server.Features.PrintingTools.Layout;
using Honua.Server.Features.PrintingTools.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.PrintingTools;

[Trait("Component", "PrintingTools")]
public sealed class PrintMapFidelityTests
{
    private const double WebMercatorRadius = 6378137.0;
    private const double MeanEarthRadius = 6371008.8;

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void GroundScaleDenominator_WebMercatorAt40North_MatchesGeodesicDistance()
    {
        var centerY = MercatorY(40.0);
        var extent = new SkiaMapRenderer.RenderExtent(-500, centerY - 500, 500, centerY + 500);

        var groundScale = PrintFrameGeometry.GroundScaleDenominator(2400, extent, 3857);

        // One Mercator kilometre along the parallel, measured on the sphere.
        var geodesicPerMercatorMetre = Haversine((40.0, MercatorX(-500)), (40.0, MercatorX(500))) / 1000.0;
        groundScale.Should().BeApproximately(2400 * geodesicPerMercatorMetre, 2400 * geodesicPerMercatorMetre * 0.01);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void GroundScaleDenominator_ProjectedNonMercator_IsUnchanged()
        => PrintFrameGeometry.GroundScaleDenominator(2400, new SkiaMapRenderer.RenderExtent(0, 4_400_000, 1000, 4_401_000), 32604)
            .Should().Be(2400);

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void FitToFrame_SquareExtentInWideFrame_KeepsOneScaleInBothAxes()
    {
        var fitted = PrintFrameGeometry.FitToFrame(new SkiaMapRenderer.RenderExtent(0, 0, 100, 100), 200, 100);

        (fitted.Width / fitted.Height).Should().BeApproximately(2.0, 1e-9);
        fitted.Should().Be(new SkiaMapRenderer.RenderExtent(-50, 0, 150, 100));
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void FitToFrame_WideExtentInSquareFrame_GrowsHeightAroundTheCentre()
        => PrintFrameGeometry.FitToFrame(new SkiaMapRenderer.RenderExtent(0, 0, 400, 100), 300, 300)
            .Should().Be(new SkiaMapRenderer.RenderExtent(0, -150, 400, 250));

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void Logical_SameFrameAt96And300Dpi_DerivesTheSameZoom()
    {
        var extent = new SkiaMapRenderer.RenderExtent(-17_400_000, 2_100_000, -17_200_000, 2_250_000);
        var at96 = PrintFrameGeometry.Logical(720 * 96 / 72, 540 * 96 / 72, 96);
        var at300 = PrintFrameGeometry.Logical(720 * 300 / 72, 540 * 300 / 72, 300);

        var zoom96 = RenderZoom.FromExtent(extent, at96.ZoomWidth, at96.ZoomHeight, 3857).Level;
        var zoom300 = RenderZoom.FromExtent(extent, at300.ZoomWidth, at300.ZoomHeight, 3857).Level;

        zoom96.Should().NotBeNull();
        zoom300.Should().BeApproximately(zoom96!.Value, 1e-3);
        at300.CanvasScale.Should().BeApproximately(300f / 96f, 1e-6f);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void ResolveServiceName_FolderServiceUrl_ResolvesThroughItsPublicPath()
    {
        var layer = new WebMapOperationalLayer { Url = "https://gis.example/rest/services/Public/Parcels/MapServer/0" };
        PrintingToolsRequestHandlers.ResolveLayerFromUrl(layer);

        PrintingToolsRequestHandlers.ResolveServiceName(FolderSnapshot(), layer, tenantId: null)
            .Should().Be("parcels-id");
        layer.ResolvedLayerId.Should().Be(0);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void ResolveServiceName_UnknownFolderPath_DoesNotResolve()
    {
        var layer = new WebMapOperationalLayer { Url = "/rest/services/Other/Roads/MapServer/0" };
        PrintingToolsRequestHandlers.ResolveLayerFromUrl(layer);

        PrintingToolsRequestHandlers.ResolveServiceName(FolderSnapshot(), layer, tenantId: null).Should().BeNull();
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void CollectUnplacedLayerWarnings_VisibleLayerThatDrewNothing_WarnsOncePerLayer()
    {
        var parcels = new WebMapOperationalLayer { Title = "Parcels", Url = "/rest/services/Public/Parcels/MapServer/0" };
        var webMap = new WebMapDefinition
        {
            OperationalLayers =
            [
                parcels,
                new WebMapOperationalLayer { Title = "Roads", Url = "/rest/services/Other/Roads/MapServer/0" },
                new WebMapOperationalLayer { Title = "Hidden", Url = "/rest/services/Gone/MapServer/0", Visibility = false }
            ]
        };

        var warnings = PrintingToolsRequestHandlers.CollectUnplacedLayerWarnings(webMap, [parcels]);

        warnings.Should().ContainSingle().Which.Description.Should().Contain("'Roads'").And.Contain("not found or is not available");
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void LegendEntriesForLayer_MatchStyle_ListsOneEntryPerClass()
    {
        var styleLayers = StyleTranslator.ParseStyleLayers("""
            {"version":8,"sources":{},"layers":[{"id":"zoning-fill","type":"fill","source":"s",
              "paint":{"fill-color":["match",["get","zone"],"R1","#ff0000","C1","#0000ff","#999999"]}}]}
            """);

        var entries = PrintingToolsRequestHandlers.LegendEntriesForLayer(
            styleLayers, new PrintingToolsRequestHandlers.LegendLayer("Zoning", MetadataV2GeometryType.Polygon), ImmutableHashSet<string>.Empty);

        entries.Select(entry => entry.Label).Should().Contain(new[] { "R1", "C1" }).And.NotContain("zoning-fill");
        entries.Should().OnlyContain(entry => entry.SwatchBytes != null && entry.SwatchBytes.Length > 0);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void LegendEntriesForLayer_ClassesOnWithheldField_CollapseToTheLayerEntry()
    {
        var styleLayers = StyleTranslator.ParseStyleLayers("""
            {"version":8,"sources":{},"layers":[{"id":"owner-fill","type":"fill","source":"s",
              "paint":{"fill-color":["match",["get","owner"],"Smith","#ff0000","#999999"]}}]}
            """);

        var entries = PrintingToolsRequestHandlers.LegendEntriesForLayer(
            styleLayers, new PrintingToolsRequestHandlers.LegendLayer("Parcels", MetadataV2GeometryType.Polygon),
            new HashSet<string>(new[] { "owner" }, StringComparer.OrdinalIgnoreCase));

        entries.Select(entry => entry.Label).Should().Equal("Parcels");
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void LegendEntriesForLayer_DistinctFilteredStyleLayers_PreservesEachCategoryEntry()
    {
        var styleLayers = StyleTranslator.ParseStyleLayers("""
            {
              "version": 8,
              "sources": {},
              "layers": [
                {"id": "residential", "type": "fill", "source": "s", "filter": ["==", ["get", "zone"], "R1"], "paint": {"fill-color": "#ff0000"}},
                {"id": "commercial", "type": "fill", "source": "s", "filter": ["==", ["get", "zone"], "C1"], "paint": {"fill-color": "#0000ff"}}
              ]
            }
            """);

        var entries = PrintingToolsRequestHandlers.LegendEntriesForLayer(
            styleLayers, new PrintingToolsRequestHandlers.LegendLayer("Zoning", MetadataV2GeometryType.Polygon), ImmutableHashSet<string>.Empty);

        entries.Select(entry => entry.Label).Should().Equal("residential", "commercial");
        entries[0].SwatchBytes.Should().NotEqual(entries[1].SwatchBytes);
    }

    private static MetadataV2GraphSnapshot FolderSnapshot() => new(new MetadataV2Graph
    {
        Revision = 1,
        Folders = [new MetadataV2Folder { Metadata = new MetadataV2ObjectMetadata { Id = "folder", Name = "Public" } }],
        Services =
        [
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "parcels-id", Name = "parcels-internal" },
                FolderId = "folder",
                PublicName = "Parcels",
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
            }
        ]
    }, "print-fidelity", DateTimeOffset.UnixEpoch);

    private static double MercatorY(double latitude)
        => WebMercatorRadius * Math.Log(Math.Tan((Math.PI / 4) + (latitude * Math.PI / 360)));

    private static double MercatorX(double x) => x / WebMercatorRadius * 180 / Math.PI;

    private static double Haversine((double Lat, double Lon) start, (double Lat, double Lon) end)
    {
        var dLat = (end.Lat - start.Lat) * Math.PI / 180;
        var dLon = (end.Lon - start.Lon) * Math.PI / 180;
        var a = Math.Pow(Math.Sin(dLat / 2), 2)
            + (Math.Cos(start.Lat * Math.PI / 180) * Math.Cos(end.Lat * Math.PI / 180) * Math.Pow(Math.Sin(dLon / 2), 2));
        return 2 * MeanEarthRadius * Math.Asin(Math.Sqrt(a));
    }
}

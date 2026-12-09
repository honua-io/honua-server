// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Styling;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Styling;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Npgsql;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Styling;

[Collection("Database")]
public sealed class CatalogDefaultStyleTests : IAsyncLifetime
{
    private const int LayerId = 1;
    private const string OgcLayerName = $"{WebAppFixture.TestServiceId}:Related_Test_Layer_1";
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{layerId}/style")]
    public async Task GetLayerStyleAsync_CatalogDefault_ReadsCurrentStyleAndPreservesFallback()
    {
        var layerStyles = _fixture.GetService<ILayerStyleCatalog>();
        await layerStyles.SetStyleAsync(LayerId, CircleStyle("#0000ff"), "{}");
        (await layerStyles.GetLayerStyleAsync(LayerId))!.MapLibreStyleJson.Should().Contain("#0000ff");
        var catalog = _fixture.GetService<IStyleCatalog>();
        var styleId = await AssociateStyleAsync("#ff0000");

        var promoted = await layerStyles.GetLayerStyleAsync(LayerId);
        promoted!.MapLibreStyleJson.Should().Contain("#ff0000");
        promoted.DrawingInfoJson.Should().BeNull();
        await catalog.UpdateStyleAsync(styleId, CircleStyle("#00ff00"), revisedBy: "operator");
        var edited = await layerStyles.GetLayerStyleAsync(LayerId);

        edited!.MapLibreStyleJson.Should().Contain("#00ff00");
        edited.StyleVersion.Should().Be(promoted.StyleVersion + 1);
        edited.StyleRevisedBy.Should().Be("operator");
        var resource = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[LayerId];
        _ = await _fixture.GetService<ILayerStyleService>().GetStyleAsync(resource, LayerId);
        (await catalog.DeleteStyleAsync(styleId)).Status.Should().Be(StyleCatalogDeleteStatus.Deleted);
        var fallback = (await layerStyles.GetLayerStyleAsync(LayerId))!;
        fallback.MapLibreStyleJson.Should().Contain("#0000ff");
        fallback.DrawingInfoJson.Should().Be("{}");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{layerId}/style")]
    public async Task SetDrawingInfo_CatalogDefault_ReleasesConnectionBeforeReread()
    {
        await AssociateStyleAsync("#ff0000");
        var builder = new NpgsqlConnectionStringBuilder(_fixture.Postgres.ConnectionString)
        {
            SearchPath = _fixture.CurrentSchema,
            MaxPoolSize = 1,
            Timeout = 2
        };
        await using var source = NpgsqlDataSource.Create(builder.ConnectionString);
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            (DbConnection)await source.OpenConnectionAsync(call.Arg<CancellationToken>()));
        var catalog = new PostgresLayerStyleCatalog(provider);

        var style = await catalog.SetDrawingInfoAsync(LayerId, "{}");

        style.Should().NotBeNull();
        style!.MapLibreStyleJson.Should().Contain("#ff0000");
        style.DrawingInfoJson.Should().BeNull();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{layerId}/style")]
    public async Task GetLayerStyle_SharedMigratedCatalogStyle_ProjectsOnlyRequestedSource()
    {
        var document = SharedSourceStyle();
        var catalog = _fixture.GetService<IStyleCatalog>();
        var id = $"shared-{Guid.NewGuid():N}";
        await catalog.CreateStyleAsync(id, document);
        (await catalog.AssociateLayerAsync(LayerId, id, ordinal: 0)).Should().BeTrue();
        (await catalog.AssociateLayerAsync(2, id, ordinal: 0)).Should().BeTrue();

        var style = await _fixture.GetService<ILayerStyleCatalog>().GetLayerStyleAsync(LayerId);
        using var projected = JsonDocument.Parse(style!.MapLibreStyleJson!);

        projected.RootElement.GetProperty("layers").EnumerateArray().Select(layer => layer.GetProperty("id").GetString())
            .Should().Equal("points", "background", "context");
        projected.RootElement.GetProperty("sources").EnumerateObject().Select(source => source.Name)
            .Should().BeEquivalentTo(new[] { "layer-1", "external" });
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{layerId}/style")]
    public async Task GetLayerStyle_UnsharedMultiSourceStyle_PreservesContext(bool catalogAssociation)
    {
        var json = SharedSourceStyle();
        var layerStyles = _fixture.GetService<ILayerStyleCatalog>();
        await layerStyles.SetMapLibreStyleAsync(LayerId, json);
        if (catalogAssociation)
        {
            var catalog = _fixture.GetService<IStyleCatalog>();
            var id = $"context-{Guid.NewGuid():N}";
            await catalog.CreateStyleAsync(id, json);
            (await catalog.AssociateLayerAsync(LayerId, id, ordinal: 0)).Should().BeTrue();
        }

        var style = await layerStyles.GetLayerStyleAsync(LayerId);

        JsonNode.DeepEquals(JsonNode.Parse(style!.MapLibreStyleJson!), JsonNode.Parse(json)).Should().BeTrue();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{layerId}/style")]
    public async Task GetLayerStyleAsync_AlternateAssociation_DoesNotReplaceLayerFallback()
    {
        var layerStyles = _fixture.GetService<ILayerStyleCatalog>();
        await layerStyles.SetMapLibreStyleAsync(LayerId, CircleStyle("#0000ff"));
        var catalog = _fixture.GetService<IStyleCatalog>();
        var styleId = $"alternate-{Guid.NewGuid():N}";
        await catalog.CreateStyleAsync(styleId, CircleStyle("#ff0000"));
        (await catalog.AssociateLayerAsync(LayerId, styleId, ordinal: 1)).Should().BeTrue();

        (await layerStyles.GetLayerStyleAsync(LayerId))!.MapLibreStyleJson.Should().Contain("#0000ff");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public Task WmsGetMap_CatalogPromotionAndEdit_RendersCurrentStyle() => RenderAsync(
        "/ogc/services/test/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&FORMAT=image/png&LAYERS=" + OgcLayerName + "&STYLES=&CRS=CRS:84&BBOX=-123,37,-122,38&WIDTH=256&HEIGHT=256");

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetLegendGraphic")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public Task WmsLegend_CatalogPromotionAndEdit_RendersCurrentStyle() => RenderAsync(
        "/ogc/services/test/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetLegendGraphic&FORMAT=image/png&LAYER=" + OgcLayerName + "&STYLE=default");

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    public Task WmtsTile_CatalogPromotionAndEdit_RendersCurrentStyle() => RenderAsync(
        "/ogc/services/test/wmts?SERVICE=WMTS&VERSION=1.0.0&REQUEST=GetTile&FORMAT=image/png&LAYER=" + OgcLayerName + "&STYLE=default&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0");

    [IntegrationTest]
    [Protocol(TestProtocols.StaticMap)]
    [Operation(Operations.Render)]
    [Endpoint("GET /static/{serviceId}/bbox/{bbox}/{dimensions}.{format}")]
    public Task StaticMap_CatalogPromotionAndEdit_RendersCurrentStyle() => RenderAsync(
        "/static/test/bbox/-123,37,-122,38/256x256.png?layers=1");

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{layerId}/style")]
    public async Task UpdateStyle_CatalogWriteFails_DoesNotReportSuccess()
    {
        var layerStyles = _fixture.GetService<ILayerStyleCatalog>();
        var failing = Substitute.For<IStyleCatalog>();
        failing.UpsertStyleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<StyleCatalogRecord>(new InvalidOperationException("Catalog unavailable.")));
        var service = new LayerStyleService(layerStyles, NullLogger<LayerStyleService>.Instance, independentStyleCatalog: failing);
        var resource = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[LayerId];
        using var document = JsonDocument.Parse(CircleStyle("#00ff00").Replace("\"source\":\"features\",", string.Empty, StringComparison.Ordinal));

        MapLibreStyleNormalizer.TryNormalize(document.RootElement, StyleLayerDescriptor.FromResource(resource, LayerId), out _, out _)
            .Should().BeTrue("the catalog failure must be reached after style validation");
        var update = () => service.UpdateStyleAsync(resource, LayerId, document.RootElement, null);

        await update.Should().ThrowAsync<InvalidOperationException>().WithMessage("Catalog unavailable.");
    }

    [IntegrationTheory]
    [InlineData("maplibre")]
    [InlineData("drawingInfo")]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{layerId}/style")]
    public async Task UpdateStyle_CatalogRevisionDiffersFromLayerRow_ReturnsTheFollowingGetRevision(string input)
    {
        var layerStyles = _fixture.GetService<ILayerStyleCatalog>();
        await layerStyles.SetMapLibreStyleAsync(LayerId, CircleStyle("#0000ff"));
        await layerStyles.SetMapLibreStyleAsync(LayerId, CircleStyle("#0000ff"));
        var layerRow = (await layerStyles.SetMapLibreStyleAsync(LayerId, CircleStyle("#ff0000")))!;
        var service = _fixture.GetService<ILayerStyleService>();
        var resource = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[LayerId];
        using var map = JsonDocument.Parse(CircleStyle("#00ff00").Replace("\"source\":\"features\",", string.Empty, StringComparison.Ordinal));
        using var drawing = JsonDocument.Parse("""{"renderer":{"type":"simple","symbol":{"type":"esriSMS","color":[0,255,0,255],"size":10}}}""");

        var update = await service.UpdateStyleAsync(resource, LayerId,
            mapLibreStyle: input == "maplibre" ? map.RootElement : null,
            drawingInfo: input == "drawingInfo" ? drawing.RootElement : null, revisedBy: "operator");

        update.Status.Should().Be(LayerStyleUpdateStatus.Updated);
        var read = (await service.GetStyleAsync(resource, LayerId))!;
        layerRow.StyleVersion.Should().BeGreaterThan(read.StyleVersion, "the catalog and fallback revisions must differ to expose a stale PUT response");
        update.Style!.StyleVersion.Should().Be(read.StyleVersion);
        update.Style.RevisedAt.Should().Be(read.RevisedAt).And.NotBeNull();
        update.Style.RevisedBy.Should().Be(read.RevisedBy).And.Be("operator");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{layerId}/style")]
    public async Task GetLayerStyleAsync_UnknownLayer_ReturnsNull()
    {
        var catalog = _fixture.GetService<ILayerStyleCatalog>();
        (await catalog.GetLayerStyleAsync(int.MaxValue)).Should().BeNull();
        (await catalog.SetDrawingInfoAsync(int.MaxValue, "{}")).Should().BeNull();
    }

    private async Task RenderAsync(string path)
    {
        await _fixture.GetService<ILayerStyleCatalog>().SetMapLibreStyleAsync(LayerId, CircleStyle("#0000ff"));
        using var initial = await _fixture.Client.GetAsync(path);
        await AssertColorAsync(initial, SKColors.Blue);
        var styleId = await AssociateStyleAsync("#ff0000");

        using var promoted = await _fixture.Client.GetAsync(path);
        await AssertColorAsync(promoted, SKColors.Red, SKColors.Blue);
        await _fixture.GetService<IStyleCatalog>().UpdateStyleAsync(styleId, CircleStyle("#00ff00"));
        using var edited = await _fixture.Client.GetAsync(path);
        await AssertColorAsync(edited, SKColors.Lime, SKColors.Red);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.PrintingTools)]
    [Operation(Operations.Print)]
    [Endpoint("POST /rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/execute")]
    public async Task Print_CatalogDefault_RendersCatalogColor()
    {
        await _fixture.GetService<ILayerStyleCatalog>().SetMapLibreStyleAsync(LayerId, CircleStyle("#0000ff"));
        await AssociateStyleAsync("#ff0000");
        var webMap = JsonSerializer.Serialize(new
        {
            mapOptions = new
            {
                extent = new
                {
                    xmin = -123,
                    ymin = 37,
                    xmax = -122,
                    ymax = 38,
                    spatialReference = new { wkid = 4326 }
                }
            },
            operationalLayers = new[] { new { url = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/1" } },
            exportOptions = new { dpi = 96, outputSize = new[] { 256, 256 } }
        });
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Web_Map_as_JSON"] = webMap,
            ["Format"] = "PNG32",
            ["Layout_Template"] = "MAP_ONLY"
        });

        using var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/PrintingTools/GPServer/Export%20Web%20Map%20Task/execute", form);

        await AssertColorAsync(response, SKColors.Red, SKColors.Blue);
    }

    private static async Task AssertColorAsync(HttpResponseMessage response, SKColor color, SKColor? previous = null)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        bitmap.Should().NotBeNull();
        bitmap.Pixels.Should().Contain(pixel => pixel.Red == color.Red && pixel.Green == color.Green && pixel.Blue == color.Blue);
        if (previous is { } old)
            bitmap.Pixels.Should().NotContain(pixel => pixel.Red == old.Red && pixel.Green == old.Green && pixel.Blue == old.Blue);
    }

    private async Task<string> AssociateStyleAsync(string color)
    {
        var catalog = _fixture.GetService<IStyleCatalog>();
        var styleId = $"default-{Guid.NewGuid():N}";
        await catalog.CreateStyleAsync(styleId, CircleStyle(color));
        (await catalog.AssociateLayerAsync(LayerId, styleId)).Should().BeTrue();
        return styleId;
    }

    private static string SharedSourceStyle()
    {
        var document = JsonNode.Parse(CircleStyle("#ff0000"))!.AsObject();
        document["sources"] = JsonNode.Parse("""{"layer-1":{"type":"vector","tiles":["/tiles/1/{z}/{x}/{y}.mvt"]},"layer-2":{"type":"vector","tiles":["/tiles/2/{z}/{x}/{y}.mvt"]},"external":{"type":"geojson","data":{"type":"FeatureCollection","features":[]}}}""");
        var first = document["layers"]![0]!.DeepClone();
        first["source"] = "layer-1";
        first["source-layer"] = "layer";
        var second = first.DeepClone();
        second["id"] = "circle-layer-2";
        second["source"] = "layer-2";
        var context = first.DeepClone().AsObject();
        context["id"] = "context";
        context["source"] = "external";
        context.Remove("source-layer");
        document["layers"] = new JsonArray(first, second,
            JsonNode.Parse("""{"id":"background","type":"background","paint":{"background-color":"#ffffff"}}"""), context);
        return document.ToJsonString();
    }

    private static string CircleStyle(string color) => """
        {"version":8,"sources":{"features":{"type":"geojson","data":{"type":"FeatureCollection","features":[]}}},"layers":[{"id":"points","type":"circle","source":"features",
        "paint":{"circle-color":"#000000","circle-radius":10}}]}
        """.Replace("#000000", color, StringComparison.Ordinal);
}

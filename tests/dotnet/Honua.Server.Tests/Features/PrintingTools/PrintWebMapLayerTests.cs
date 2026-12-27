// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;
using Honua.Infrastructure.Services;
using Honua.Server.Features.PrintingTools;
using Honua.Server.Features.PrintingTools.Models;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.PrintingTools;

// What the web map says about each operational layer reaches the printed map: the layer's saved
// presentation, the service's drawing order, the sublayers turned on and the layer filters.
[Trait("Component", "PrintingTools")]
public sealed class PrintWebMapLayerTests
{
    private const string ServiceId = "print-layers";
    private const string ServiceUrl = "https://host/rest/services/print-layers/MapServer";
    private const string RedFillDrawingInfo =
        """{"renderer":{"type":"simple","symbol":{"type":"esriSFS","style":"esriSFSSolid","color":[255,0,0,255],"outline":{"type":"esriSLS","style":"esriSLSSolid","color":[255,0,0,255],"width":1}}}}""";

    private readonly List<(int StorageLayerId, FeatureQuery Query)> _queries = [];

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_LayerWithSavedDrawingInfo_PrintsTheSavedPresentation()
    {
        var layers = new[] { new PrintLayer(0, 94_101, RedFillDrawingInfo) };

        var execution = await ExecuteAsync(layers, $$"""{"url":"{{ServiceUrl}}/0"}""");

        using var bitmap = SKBitmap.Decode(execution!.OutputBytes);
        var centre = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        centre.Red.Should().BeGreaterThan(200);
        centre.Green.Should().BeLessThan(60);
        centre.Blue.Should().BeLessThan(60);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_ServiceLevelLayer_PaintsLayerZeroLast()
    {
        var layers = new[] { new PrintLayer(1, 94_211), new PrintLayer(0, 94_210), new PrintLayer(2, 94_212) };

        await ExecuteAsync(layers, $$"""{"url":"{{ServiceUrl}}"}""");

        _queries.Select(query => query.StorageLayerId).Should().Equal(94_212, 94_211, 94_210);
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData(",\"visibleLayers\":[0,1]")]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_LayersAlsoPublishedToStac_PrintsEachLayerOnce(string layerSelection)
    {
        var layers = new[] { new PrintLayer(0, 94_220) { InStac = true }, new PrintLayer(1, 94_221) { InStac = true } };

        await ExecuteAsync(layers, $$"""{"url":"{{ServiceUrl}}"{{layerSelection}}}""");

        _queries.Select(query => query.StorageLayerId).Should().Equal(94_221, 94_220);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_ServiceLevelLayerWithVisibleLayers_PrintsOnlyThoseSublayers()
    {
        var layers = new[] { new PrintLayer(0, 94_310), new PrintLayer(1, 94_311), new PrintLayer(2, 94_312) };

        await ExecuteAsync(layers, $$"""{"url":"{{ServiceUrl}}","visibleLayers":[1]}""");

        _queries.Select(query => query.StorageLayerId).Should().Equal(94_311);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_VisibleLayersWithNamesAndNumericStrings_PrintsTheNumberedSublayers()
    {
        var layers = new[] { new PrintLayer(0, 94_320), new PrintLayer(1, 94_321), new PrintLayer(2, 94_322) };

        await ExecuteAsync(layers, $$"""{"url":"{{ServiceUrl}}","visibleLayers":["roads","1",2.5,null,{"id":0}]}""");

        _queries.Select(query => query.StorageLayerId).Should().Equal(94_321);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_SublayersWithStringIds_FiltersOnlyTheNumberedSublayer()
    {
        var layers = new[] { new PrintLayer(0, 94_330), new PrintLayer(1, 94_331) };
        const string openOnly = """{"definitionExpression":"status = 'Open'"}""";

        await ExecuteAsync(
            layers,
            $$"""{"url":"{{ServiceUrl}}","layers":[{"id":"roads","layerDefinition":{{openOnly}}},{"id":"1","layerDefinition":{{openOnly}}}]}""");

        _queries.Single(query => query.StorageLayerId == 94_331).Query.SqlFilter.Should().NotBeNull();
        _queries.Single(query => query.StorageLayerId == 94_330).Query.SqlFilter.Should().BeNull();
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void ParseWebMapJson_WmsLayerWithNamedSublayers_KeepsTheOtherOperationalLayers()
    {
        var webMap = PrintingToolsRequestHandlers.ParseWebMapJson(
            $$"""{"operationalLayers":[{"url":"https://wms.example.test/wms","visibleLayers":["ortho"],"layers":[{"id":"ortho"}]},{"url":"{{ServiceUrl}}/0"}]}""");

        webMap!.OperationalLayers.Should().HaveCount(2);
        webMap.OperationalLayers![0].VisibleLayers.Should().BeEmpty();
        webMap.OperationalLayers[0].Layers!.Single().Id.Should().BeNull();
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_LayerDefinitionExpression_FiltersThePrintedFeatures()
    {
        var layers = new[] { new PrintLayer(0, 94_410) };

        await ExecuteAsync(layers, $$$"""{"url":"{{{ServiceUrl}}}/0","layerDefinition":{"definitionExpression":"status = 'Open'"}}""");

        var filter = _queries.Should().ContainSingle().Subject.Query.SqlFilter;
        filter.Should().NotBeNull();
        filter!.Sql.Should().Contain("status");
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_SublayerDefinitionExpression_FiltersOnlyThatSublayer()
    {
        var layers = new[] { new PrintLayer(0, 94_510), new PrintLayer(1, 94_511) };

        await ExecuteAsync(
            layers,
            $$$"""{"url":"{{{ServiceUrl}}}","layers":[{"id":1,"layerDefinition":{"definitionExpression":"status = 'Open'"}}]}""");

        _queries.Single(query => query.StorageLayerId == 94_511).Query.SqlFilter.Should().NotBeNull();
        _queries.Single(query => query.StorageLayerId == 94_510).Query.SqlFilter.Should().BeNull();
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_DefinitionExpressionNamingHiddenField_IsRejectedWithoutReadingFeatures()
    {
        var layers = new[] { new PrintLayer(0, 94_610) };

        var act = () => ExecuteAsync(
            layers,
            $$$"""{"url":"{{{ServiceUrl}}}/0","layerDefinition":{"definitionExpression":"salary > 1"}}""");

        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("salary");
        _queries.Should().BeEmpty();
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void CollectWarnings_LayerDrawingInfoOverride_WarnsThatItWasNotApplied()
    {
        var webMap = PrintingToolsRequestHandlers.ParseWebMapJson(
            $$"""{"operationalLayers":[{"title":"Zoning","url":"{{ServiceUrl}}/0","layerDefinition":{"drawingInfo":""" + RedFillDrawingInfo + "}}]}")!;

        var warnings = PrintingToolsRequestHandlers.CollectWarnings(webMap, NullLogger.Instance);

        warnings.Should().ContainSingle().Which.Description.Should().Contain("Zoning").And.Contain("drawingInfo");
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_LayersOutsideMinOrMaxScale_AreOmittedWithoutUnplacedWarning()
    {
        var layers = new[]
        {
            new PrintLayer(0, 94_700) { MinScale = 10_000 },
            new PrintLayer(1, 94_701) { MinScale = 100_000, MaxScale = 10_000 },
            new PrintLayer(2, 94_702) { MaxScale = 100_000 }
        };

        var execution = await ExecuteAsync(
            layers, $$"""{"url":"{{ServiceUrl}}"}""", new PrintTestOptions(Scale: 50_000));

        execution.Should().NotBeNull();
        _queries.Select(query => query.StorageLayerId).Should().Equal(94_701);
        execution!.Warnings.Should().BeEmpty();
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_LayoutPrint_LegendMatchesScaleFilteredLayers()
    {
        var layers = new[]
        {
            new PrintLayer(0, 94_710) { MinScale = 10_000 },
            new PrintLayer(1, 94_711) { MinScale = 100_000 }
        };

        var layoutOptions = new PrintTestOptions(
            TemplateName: "Letter ANSI A Landscape",
            Scale: 50_000,
            ExtraJson: ", \"layoutOptions\": { \"showLegend\": true }");
        var withScaleHidden = await ExecuteAsync(
            layers, $$"""{"url":"{{ServiceUrl}}"}""", layoutOptions);
        var queriesWithScaleHidden = _queries.Select(query => query.StorageLayerId).ToArray();
        _queries.Clear();

        var withLayerHidden = await ExecuteAsync(
            [layers[1]], $$"""{"url":"{{ServiceUrl}}"}""", layoutOptions);

        queriesWithScaleHidden.Should().Equal(94_711);
        withScaleHidden!.Warnings.Should().BeEmpty();
        withScaleHidden.OutputBytes.Should().Equal(withLayerHidden!.OutputBytes);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_ExtentDerivedScale_HidesLayerWhenZoomedOutPastMinScale()
    {
        var layers = new[]
        {
            new PrintLayer(0, 94_720) { MinScale = 5_000_000 },
            new PrintLayer(1, 94_721)
        };

        await ExecuteAsync(layers, $$"""{"url":"{{ServiceUrl}}"}""");

        // Extent [0,0,10,10] in EPSG:4326 at 64px / 96 DPI is ~1:66,000,000, beyond MinScale 5,000,000.
        _queries.Select(query => query.StorageLayerId).Should().Equal(94_721);
    }

    private sealed record PrintTestOptions(string TemplateName = "MAP_ONLY", double? Scale = null, string ExtraJson = "");

    private async Task<PrintExecution?> ExecuteAsync(
        IReadOnlyList<PrintLayer> layers,
        string operationalLayerJson,
        PrintTestOptions? options = null)
    {
        var resolved = options ?? new PrintTestOptions();
        var snapshot = Snapshot(layers);
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceV2Async(ServiceId, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(snapshot.Graph.Services[0]));
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var reader = RecordingReader();
        await using var services = AuthorizationServices(reader);
        var scaleJson = resolved.Scale.HasValue
            ? $", \"scale\": {resolved.Scale.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : string.Empty;
        var webMap = PrintingToolsRequestHandlers.ParseWebMapJson($$"""
            {
              "mapOptions": { "extent": { "xmin": 0, "ymin": 0, "xmax": 10, "ymax": 10 }{{scaleJson}} },
              "exportOptions": { "outputSize": [64, 64] }{{resolved.ExtraJson}},
              "operationalLayers": [{{operationalLayerJson}}]
            }
            """)!;

        return await PrintingToolsRequestHandlers.ExecuteAsync(
            webMap, "PNG32", resolved.TemplateName, 96, validator, graph, reader,
            Substitute.For<ILayerStyleCatalog>(), NullLogger.Instance, CancellationToken.None,
            callerPrincipal: new ClaimsPrincipal(new ClaimsIdentity()),
            authorizationServices: services);
    }

    private static ServiceProvider AuthorizationServices(IFeatureReader reader) => new ServiceCollection()
        .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()))
        .AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()))
        .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
        .AddSingleton(reader)
        .AddSingleton<IGeoServicesStyleConverter>(new GeoServicesStyleConverter())
        .AddSingleton<IFilterExpressionService>(new FilterExpressionService(
            new FilterExpressionTranslator(new PostgresSqlFilterTranslator(useJsonAttributes: true))))
        .BuildServiceProvider();

    private IFeatureReader RecordingReader()
    {
        var polygon = new GeometryFactory().CreatePolygon(
        [
            new Coordinate(-5, -5), new Coordinate(15, -5), new Coordinate(15, 15), new Coordinate(-5, 15), new Coordinate(-5, -5)
        ]);
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(polygon),
            ImmutableDictionary<string, object?>.Empty.Add("status", "Open"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.ArgAt<FeatureQuery>(1);
                if ((query.Offset ?? 0) > 0)
                {
                    return QueryResult<Feature>.Empty();
                }

                _queries.Add((call.ArgAt<int>(0), query));
                return QueryResult<Feature>.Create(1, [feature]);
            });
        return reader;
    }

    private static MetadataV2GraphSnapshot Snapshot(IReadOnlyList<PrintLayer> layers)
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        return new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Revision = 1,
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = ServiceId, Name = ServiceId },
                    Status = active
                }
            ],
            Resources = [.. layers.Select(layer => Resource(layer, active))],
            StorageBindings = [.. layers.Select(layer => new MetadataV2StorageBinding
            {
                Metadata = new MetadataV2ObjectMetadata { Id = $"binding-{layer.LayerIndex}", Name = $"binding-{layer.LayerIndex}" },
                ResourceId = $"res-{layer.LayerIndex}",
                StorageLayerId = layer.StorageLayerId,
                Status = active
            })],
            Publications =
            [
                .. layers.Select(layer => Publication(layer, "pub", ServiceProtocols.FeatureServer)),
                .. layers.Where(layer => layer.InStac).Select(layer => Publication(layer, "pub-stac", ServiceProtocols.Stac))
            ]
        }, "print-web-map-layers", DateTimeOffset.UnixEpoch);
    }

    private static MetadataV2Layer Publication(PrintLayer layer, string idPrefix, string publishedFor) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"{idPrefix}-{layer.LayerIndex}", Name = $"{idPrefix}-{layer.LayerIndex}" },
        PublicationType = Enum.GetValues<MetadataV2LayerType>().Single(type => ServiceProtocols.IsPreferredPublicationType(publishedFor, type)),
        ServiceId = ServiceId,
        ResourceId = $"res-{layer.LayerIndex}",
        StorageBindingId = $"binding-{layer.LayerIndex}",
        LayerIndex = layer.LayerIndex,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
    };

    private static MetadataV2Object Resource(PrintLayer layer, MetadataV2Status status) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"res-{layer.LayerIndex}", Name = $"layer_{layer.LayerIndex}" },
        AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Polygon },
        Display = layer.MinScale.HasValue || layer.MaxScale.HasValue
            ? new MetadataV2ObjectDisplay { MinScale = layer.MinScale, MaxScale = layer.MaxScale }
            : null,
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "salary", Type = MetadataV2FieldType.Double, Hidden = true }
        ],
        Extensions = layer.DrawingInfo is null
            ? new Dictionary<string, JsonElement>()
            : new Dictionary<string, JsonElement> { ["geoservices:drawingInfo"] = JsonElement.Parse(layer.DrawingInfo) },
        StorageBindingIds = [$"binding-{layer.LayerIndex}"],
        PrimaryStorageBindingId = $"binding-{layer.LayerIndex}",
        Status = status
    };

    private sealed record PrintLayer(int LayerIndex, int StorageLayerId, string? DrawingInfo = null)
    {
        public bool InStac { get; init; }
        public double? MinScale { get; init; }
        public double? MaxScale { get; init; }
    }
}

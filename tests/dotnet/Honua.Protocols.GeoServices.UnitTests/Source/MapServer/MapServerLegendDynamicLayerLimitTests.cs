// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.MapServer;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

public sealed class MapServerLegendDynamicLayerLimitTests
{
    private const string ServiceName = "legend-dynamic-simple";
    private const string SavedClassifiedDrawingInfoJson = """
        {
          "renderer": {
            "type": "uniqueValue",
            "field1": "category",
            "uniqueValueInfos": [
              {
                "value": "residential",
                "label": "Residential",
                "symbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [0, 128, 0, 255], "size": 6 }
              },
              {
                "value": "commercial",
                "label": "Commercial",
                "symbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [0, 0, 255, 255], "size": 6 }
              }
            ]
          }
        }
        """;

    private const string DynamicSimpleLayersJson = """
        [
          {
            "id": 0,
            "source": { "type": "mapLayer", "mapLayerId": 0 },
            "drawingInfo": {
              "renderer": {
                "type": "simple",
                "symbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [255, 0, 0, 255], "size": 8 }
              }
            }
          }
        ]
        """;

    private const string SimpleMapLibreStyleJson = """
        {
          "version": 8,
          "layers": [
            {
              "id": "dynamic-simple",
              "type": "circle",
              "paint": { "circle-color": "#ff0000", "circle-radius": 6 }
            }
          ]
        }
        """;

    [UnitTheory]
    [InlineData("""{"renderer":{"type":5,"uniqueValueInfos":[]}}""")]
    [InlineData("""{"renderer":{"type":{"name":"uniqueValue"}}}""")]
    [InlineData("""{"renderer":{"type":["classBreaks"]}}""")]
    [InlineData("""{"renderer":{"type":true}}""")]
    public void TryValidateDynamicLayerLegendLimits_NonStringRendererType_DoesNotThrow(string drawingInfoJson)
    {
        string? error = null;

        var validate = () => MapServerEndpoints.TryValidateDynamicLayerLegendLimits([drawingInfoJson], out error);

        validate.Should().NotThrow().Which.Should().BeTrue();
        error.Should().BeNull();
    }

    [UnitTest]
    public void TryValidateDynamicLayerLegendLimits_OversizedUniqueValueRenderer_IsRefused()
    {
        var infos = string.Join(',', Enumerable.Range(0, MapServerEndpoints.MaxLegendEntriesPerLayer + 1)
            .Select(static value => "{\"value\":\"" + value.ToString(CultureInfo.InvariantCulture) + "\",\"symbol\":{}}"));
        var drawingInfoJson = "{\"renderer\":{\"type\":\"uniqueValue\",\"uniqueValueInfos\":[" + infos + "]}}";

        var valid = MapServerEndpoints.TryValidateDynamicLayerLegendLimits([drawingInfoJson], out var error);

        valid.Should().BeFalse();
        error.Should().Contain("legend entries");
    }

    [UnitTest]
    public async Task HandleLegend_DynamicSimpleRendererOverSavedClassifiedRenderer_ReturnsDynamicSimpleEntry()
    {
        var graph = BuildSavedLegendGraph([("res-classified", "classified_points", 741, 0, SavedClassifiedDrawingInfoJson)]);
        var (result, _) = await InvokeHandleLegendWithContextAsync(
            graph,
            QueryString.Create(
            [
                new KeyValuePair<string, string?>("f", "json"),
                new KeyValuePair<string, string?>("dynamicLayers", DynamicSimpleLayersJson),
            ]));
        var legend = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Subject.Value!;

        legend.Layers.Should().ContainSingle();
        legend.Layers![0].Legend.Should().ContainSingle();
        legend.Layers[0].Legend![0].Label.Should().Be("dynamic-simple");
    }

    [UnitTest]
    public async Task HandleLegend_SavedClassifiedRendererWithoutDynamicOverride_ReturnsSavedClassEntries()
    {
        var graph = BuildSavedLegendGraph([("res-classified", "classified_points", 741, 0, SavedClassifiedDrawingInfoJson)]);
        var (result, _) = await InvokeHandleLegendWithContextAsync(graph, QueryString.Create("f", "json"));
        var legend = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Subject.Value!;

        legend.Layers.Should().ContainSingle();
        legend.Layers![0].Legend!.Select(static entry => entry.Label)
            .Should().Equal("Residential", "Commercial");
    }

    [UnitTheory]
    [InlineData("[]")]
    [InlineData("\"not-an-object\"")]
    [InlineData("""{"renderer":{"type":123,"uniqueValueInfos":[]}}""")]
    public async Task HandleLegend_MalformedStyleResourceDrawingInfo_FallsBackWithout500(string malformedDrawingInfoJson)
    {
        var style = MetadataV2StyleResourceFactory.BuildStyleResource(
            "bad-style",
            mapLibreStyleJson: """{"version":8,"layers":[]}""",
            title: null,
            description: null,
            drawingInfoJson: malformedDrawingInfoJson,
            styleVersion: 1,
            createdAt: DateTimeOffset.UnixEpoch,
            updatedAt: DateTimeOffset.UnixEpoch);
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddResource("res-0", "roads", MetadataV2ObjectType.FeatureDataset, fields: IdFields(), spatial: PointSpatial())
            .AddStorageBinding("bind-0", "res-0", "public.roads", storageLayerId: 10)
            .AddService("svc-legend", ServiceName, protocols: [ServiceProtocols.MapServer])
            .AddPublication("pub-0", "svc-legend", "res-0", layerIndex: 0, storageBindingId: "bind-0")
            .Build();
        var graph = baseGraph with
        {
            Resources = [.. baseGraph.Resources.Select(r => r.Metadata.Id == "res-0"
                ? r with { StyleResourceIds = [style.Metadata.Id] }
                : r), style]
        };

        var (result, _) = await InvokeHandleLegendWithContextAsync(graph, new QueryString("?f=json"));

        (result as IStatusCodeHttpResult)?.StatusCode.Should().NotBe(StatusCodes.Status500InternalServerError);
        var legend = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Subject.Value!;
        legend.Layers.Should().ContainSingle();
        legend.Layers![0].Legend.Should().NotBeEmpty();
    }

    [UnitTest]
    public async Task HandleLegend_SavedRendererExceedingPerLayerClassLimit_ReportsExplicitTruncationOrAllEntries()
    {
        const int classCount = MapServerEndpoints.MaxLegendEntriesPerLayer + 6;
        var drawingInfoJson = BuildUniqueValueDrawingInfoJson(classCount);
        var graph = BuildSavedLegendGraph([("res-0", "classes", 10, 0, drawingInfoJson)]);

        using var json = await InvokeHandleLegendJsonAsync(graph);
        var layers = json.RootElement.GetProperty("layers");
        layers.GetArrayLength().Should().Be(1);
        var layer0 = layers[0];
        var entriesCount = layer0.GetProperty("legend").GetArrayLength();
        var responseTruncated = json.RootElement.TryGetProperty("truncated", out var rt) && rt.GetBoolean();
        var layerTruncated = layer0.TryGetProperty("truncated", out var lt) && lt.GetBoolean();

        (entriesCount == classCount || (responseTruncated && layerTruncated)).Should().BeTrue(
            $"expected either all {classCount} entries or explicit truncation flags, got {entriesCount} entries and payload {json.RootElement}");
    }

    [UnitTest]
    public async Task HandleLegend_FiveLayersExceedingPerRequestClassLimit_ReportsExplicitTruncationOrNonEmptyLaterLayer()
    {
        const int classesPerLayer = MapServerEndpoints.MaxLegendEntriesPerLayer;
        var drawingInfoJson = BuildUniqueValueDrawingInfoJson(classesPerLayer);
        var specs = Enumerable.Range(0, 5)
            .Select(i => ($"res-{i}", $"layer_{i}", 20 + i, i, drawingInfoJson))
            .ToArray();
        var graph = BuildSavedLegendGraph(specs);

        using var json = await InvokeHandleLegendJsonAsync(graph);
        var layers = json.RootElement.GetProperty("layers");
        layers.GetArrayLength().Should().Be(5);
        var fifthLayer = layers[4];
        var fifthCount = fifthLayer.GetProperty("legend").GetArrayLength();
        var responseTruncated = json.RootElement.TryGetProperty("truncated", out var rt) && rt.GetBoolean();
        var fifthTruncated = fifthLayer.TryGetProperty("truncated", out var lt) && lt.GetBoolean();

        (fifthCount > 0 || (responseTruncated && fifthTruncated)).Should().BeTrue(
            $"expected either non-empty 5th layer or explicit truncation flags, got {fifthCount} entries and payload {json.RootElement}");
    }

    private static string BuildUniqueValueDrawingInfoJson(int classCount)
    {
        var infos = string.Join(',', Enumerable.Range(0, classCount).Select(static i =>
            FormattableString.Invariant(
                $"{{\"value\":\"v{i}\",\"label\":\"Label {i}\",\"symbol\":{{\"type\":\"esriSMS\",\"style\":\"esriSMSCircle\",\"color\":[200,40,40,255],\"size\":6}}}}")));
        return "{\"renderer\":{\"type\":\"uniqueValue\",\"field1\":\"category\",\"uniqueValueInfos\":[" + infos + "]}}";
    }

    private static MetadataV2Graph BuildSavedLegendGraph(
        (string ResourceId, string Name, int StorageLayerId, int LayerIndex, string DrawingInfoJson)[] specs)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-legend", ServiceName, protocols: [ServiceProtocols.MapServer]);
        foreach (var (resourceId, name, storageLayerId, layerIndex, drawingInfoJson) in specs)
        {
            var extensions = new Dictionary<string, JsonElement>
            {
                ["geoservices:drawingInfo"] = JsonElement.Parse(drawingInfoJson),
            };
            builder
                .AddResource(resourceId, name, MetadataV2ObjectType.FeatureDataset, fields: IdFields(), spatial: PointSpatial(), extensions: extensions)
                .AddStorageBinding($"bind-{layerIndex}", resourceId, $"public.{name}", storageLayerId: storageLayerId)
                .AddPublication($"pub-{layerIndex}", "svc-legend", resourceId, layerIndex: layerIndex, storageBindingId: $"bind-{layerIndex}");
        }
        return builder.Build();
    }

    private static List<MetadataV2Field> IdFields()
        =>
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = true },
        ];

    private static MetadataV2ObjectSpatial PointSpatial()
        => new()
        {
            SpatialReference = MetadataV2SpatialReference.WebMercator,
            GeometryType = MetadataV2GeometryType.Point,
            Bbox = new MetadataV2Bbox { West = 0, South = 0, East = 100, North = 100 },
        };

    private static async Task<JsonDocument> InvokeHandleLegendJsonAsync(MetadataV2Graph graph)
    {
        var (result, context) = await InvokeHandleLegendWithContextAsync(graph, new QueryString("?f=json"));
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    private static async Task<(IResult Result, DefaultHttpContext Context)> InvokeHandleLegendWithContextAsync(
        MetadataV2Graph graph,
        QueryString queryString)
    {
        var services = await BuildLegendTestServicesAsync(graph);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.QueryString = queryString;
        context.Request.RouteValues["serviceId"] = ServiceName;

        var method = typeof(MapServerEndpoints).GetMethod("HandleLegend", BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();
        var result = await (Task<IResult>)method!.Invoke(null, [context])!;
        return (result, context);
    }

    private static async Task<ServiceProvider> BuildLegendTestServicesAsync(MetadataV2Graph graph)
    {
        var graphProvider = new TestMetadataV2GraphProvider(graph);
        var snapshot = await graphProvider.GetCurrentAsync(CancellationToken.None);
        var routeValidator = Substitute.For<IRouteParameterValidator>();
        routeValidator.ValidateServiceId(Arg.Any<HttpContext>()).Returns(ValidationResult<string>.Success(ServiceName));
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async(ServiceName, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(snapshot.Graph.Services[0], snapshot));
        resourceValidator.ValidateServiceV2Async(ServiceName, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(snapshot.Graph.Services[0], snapshot));
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(AccessDecision.Allowed());
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray<string>.Empty));
        var styleConverter = Substitute.For<IGeoServicesStyleConverter>();
        styleConverter.Convert(Arg.Any<JsonElement>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<MetadataV2GeometryType>())
            .Returns(new GeoServicesStyleConversionResult(SimpleMapLibreStyleJson, []));

        return new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(routeValidator)
            .AddSingleton(resourceValidator)
            .AddSingleton(Options.Create(new LimitsOptions()))
            .AddSingleton(Options.Create(new MapServerDynamicLayersOptions()))
            .AddSingleton(evaluator)
            .AddSingleton(maskSource)
            .AddSingleton(Substitute.For<ICommonQueryValidator>())
            .AddSingleton(Substitute.For<ILayerStyleCatalog>())
            .AddSingleton(styleConverter)
            .AddLogging()
            .BuildServiceProvider();
    }
}

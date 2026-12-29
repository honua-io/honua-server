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
        var legend = await InvokeHandleLegendAsync(QueryString.Create(
        [
            new KeyValuePair<string, string?>("f", "json"),
            new KeyValuePair<string, string?>("dynamicLayers", DynamicSimpleLayersJson),
        ]));

        legend.Layers.Should().ContainSingle();
        legend.Layers![0].Legend.Should().ContainSingle();
        legend.Layers[0].Legend![0].Label.Should().Be("dynamic-simple");
    }

    [UnitTest]
    public async Task HandleLegend_SavedClassifiedRendererWithoutDynamicOverride_ReturnsSavedClassEntries()
    {
        var legend = await InvokeHandleLegendAsync(QueryString.Create("f", "json"));

        legend.Layers.Should().ContainSingle();
        legend.Layers![0].Legend!.Select(static entry => entry.Label)
            .Should().Equal("Residential", "Commercial");
    }

    private static async Task<LegendResponse> InvokeHandleLegendAsync(QueryString queryString)
    {
        var graphProvider = CreateClassifiedLayerGraph();
        var snapshot = await graphProvider.GetCurrentAsync(CancellationToken.None);
        var context = CreateLegendContext(graphProvider, snapshot, queryString);
        var method = typeof(MapServerEndpoints).GetMethod("HandleLegend", BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var result = await (Task<IResult>)method!.Invoke(null, [context])!;
        return result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Subject.Value!;
    }

    private static TestMetadataV2GraphProvider CreateClassifiedLayerGraph()
    {
        using var savedDrawingInfo = JsonDocument.Parse(SavedClassifiedDrawingInfoJson);
        var extensions = new Dictionary<string, JsonElement>
        {
            ["geoservices:drawingInfo"] = savedDrawingInfo.RootElement.Clone(),
        };

        return new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-classified",
                "classified_points",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = true },
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    GeometryType = MetadataV2GeometryType.Point,
                    SpatialReference = MetadataV2SpatialReference.WebMercator,
                    Bbox = new MetadataV2Bbox { West = 0, South = 0, East = 100, North = 100 },
                },
                extensions: extensions)
            .AddStorageBinding("bind-classified", "res-classified", "public.classified_points", storageLayerId: 741)
            .AddService("svc-legend-dynamic", ServiceName, protocols: [ServiceProtocols.MapServer])
            .AddPublication("pub-classified", "svc-legend-dynamic", "res-classified", layerIndex: 0, storageBindingId: "bind-classified")
            .BuildProvider();
    }

    private static DefaultHttpContext CreateLegendContext(
        IMetadataV2GraphProvider graphProvider,
        MetadataV2GraphSnapshot snapshot,
        QueryString queryString)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = CreateLegendServiceProvider(graphProvider, snapshot),
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.QueryString = queryString;
        context.Request.RouteValues["serviceId"] = ServiceName;
        return context;
    }

    private static ServiceProvider CreateLegendServiceProvider(
        IMetadataV2GraphProvider graphProvider,
        MetadataV2GraphSnapshot snapshot)
    {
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
            .AddSingleton(graphProvider)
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

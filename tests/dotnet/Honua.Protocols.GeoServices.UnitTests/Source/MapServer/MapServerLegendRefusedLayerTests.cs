// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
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

// A layer the caller's field-mask policy refuses is left out of the legend, as it is left out of the layer listings.
public sealed class MapServerLegendRefusedLayerTests
{
    private const string ServiceName = "legendmap";

    [UnitTest]
    public async Task HandleLegend_OneLayerRefusedByFieldMask_ListsTheOtherLayers()
    {
        var graphProvider = CreateTwoLayerGraph();
        var snapshot = await graphProvider.GetCurrentAsync(CancellationToken.None);
        var context = CreateLegendContext(graphProvider, snapshot);
        var method = typeof(MapServerEndpoints).GetMethod("HandleLegend", BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var result = await (Task<IResult>)method!.Invoke(null, [context])!;

        (result as IStatusCodeHttpResult)?.StatusCode.Should().NotBe(StatusCodes.Status500InternalServerError);
        var legend = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Subject.Value!;
        legend.Layers!.Select(static layer => layer.LayerId).Should().Equal(0);
    }

    private static TestMetadataV2GraphProvider CreateTwoLayerGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-open", "open_points", MetadataV2ObjectType.FeatureDataset, fields: Fields(), spatial: Spatial())
            .AddResource("res-refused", "refused_points", MetadataV2ObjectType.FeatureDataset, fields: Fields(), spatial: Spatial())
            .AddStorageBinding("bind-open", "res-open", "public.open_points", storageLayerId: 3)
            .AddStorageBinding("bind-refused", "res-refused", "public.refused_points", storageLayerId: 4)
            .AddService("svc-legend", ServiceName, protocols: [ServiceProtocols.MapServer])
            .AddPublication("pub-open", "svc-legend", "res-open", layerIndex: 0, storageBindingId: "bind-open")
            .AddPublication("pub-refused", "svc-legend", "res-refused", layerIndex: 1, storageBindingId: "bind-refused")
            .BuildProvider();

    private static List<MetadataV2Field> Fields()
        => [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] }];

    private static MetadataV2ObjectSpatial Spatial()
        => new()
        {
            SpatialReference = MetadataV2SpatialReference.WebMercator,
            Bbox = new MetadataV2Bbox { West = 0, South = 0, East = 100, North = 100 },
        };

    private static DefaultHttpContext CreateLegendContext(IMetadataV2GraphProvider graphProvider, MetadataV2GraphSnapshot snapshot)
    {
        var services = new ServiceCollection()
            .AddSingleton(graphProvider)
            .AddSingleton(RouteValidator())
            .AddSingleton(ResourceValidator(snapshot))
            .AddSingleton(Options.Create(new LimitsOptions()))
            .AddSingleton(Options.Create(new MapServerDynamicLayersOptions()))
            .AddSingleton(AllowAllEvaluator())
            .AddSingleton(RefusingMaskSource())
            .AddSingleton(Substitute.For<ICommonQueryValidator>())
            .AddSingleton(Substitute.For<ILayerStyleCatalog>())
            .AddSingleton(Substitute.For<IGeoServicesStyleConverter>())
            .AddLogging()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.QueryString = new QueryString("?f=json");
        context.Request.RouteValues["serviceId"] = ServiceName;
        return context;
    }

    private static IRouteParameterValidator RouteValidator()
    {
        var routeValidator = Substitute.For<IRouteParameterValidator>();
        routeValidator.ValidateServiceId(Arg.Any<HttpContext>()).Returns(ValidationResult<string>.Success(ServiceName));
        return routeValidator;
    }

    private static IResourceValidator ResourceValidator(MetadataV2GraphSnapshot snapshot)
    {
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async(ServiceName, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(snapshot.Graph.Services[0], snapshot));
        resourceValidator.ValidateServiceV2Async(ServiceName, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(snapshot.Graph.Services[0], snapshot));
        return resourceValidator;
    }

    private static IFieldMaskSource RefusingMaskSource()
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<MetadataV2Object>().Metadata.Id == "res-refused"
                ? throw new ResourceAccessDeniedException()
                : Task.FromResult(ImmutableArray<string>.Empty));
        return maskSource;
    }

    private static IAccessPolicyEvaluator AllowAllEvaluator()
    {
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(AccessDecision.Allowed());
        return evaluator;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Maps;
using Honua.Protocols.Ogc.Api.Maps.Handlers;
using Honua.Protocols.Ogc.Api.Maps.Models;
using Honua.Protocols.Ogc.Api.Tiles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests;

public sealed class Wave5Mask403SweepTests
{
    [UnitTest]
    public async Task TilesResolveDatasetLayersAsync_RefusedLayerByFieldMask_OmitsLayerAndReturns403WhenNoneLeft()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-refused", "refused_tiles", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-refused", "res-refused", "public.refused_tiles", storageLayerId: 5)
            .AddService("svc-tiles", "tiles", protocols: [ServiceProtocols.OgcApiTiles])
            .AddPublication("pub-refused", "svc-tiles", "res-refused", layerIndex: 5, storageBindingId: "bind-refused")
            .BuildProvider();

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(AllowAllEvaluator())
            .AddSingleton(maskSource)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var method = typeof(TilesEndpoints).GetMethod(
            "ResolveDatasetLayersAsync",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var task = (Task)method!.Invoke(null, [null, graphProvider, context, CancellationToken.None])!;
        await task;
        var tuple = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var error = (IResult?)tuple.GetType().GetField("Item2")!.GetValue(tuple);

        (error as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await maskSource.Received().ResolveAsync(
            Arg.Is<MetadataV2Object>(resource => resource.Metadata.Id == "res-refused"),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task OgcMapsRenderingHandler_DatasetMapWithRefusedLayerByFieldMask_Returns403Forbidden()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-refused",
                "refused_map",
                MetadataV2ObjectType.FeatureDataset,
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    Bbox = new MetadataV2Bbox { West = 0, South = 0, East = 1, North = 1 },
                })
            .AddStorageBinding("bind-refused", "res-refused", "public.refused_map", storageLayerId: 9)
            .AddService("svc-maps", "maps", protocols: ["OGC-API-Maps"])
            .AddPublication("pub-refused", "svc-maps", "res-refused", layerIndex: 9, storageBindingId: "bind-refused")
            .BuildProvider();

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var renderer = Substitute.For<IRasterMapRenderer>();
        var styleProjection = Substitute.For<IOgcStyleProjection>();
        var handler = new OgcMapsRenderingHandler(
            graphProvider,
            renderer,
            styleProjection,
            NullLogger<OgcMapsRenderingHandler>.Instance);

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(AllowAllEvaluator())
            .AddSingleton(maskSource)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var request = new OgcMapRequest { Width = 256, Height = 256, F = "png" };
        var result = await handler.RenderDatasetMapAsync([], request, context, CancellationToken.None);

        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await renderer.DidNotReceiveWithAnyArgs().RenderDatasetMapAsync(default!, default!, default);
    }

    [UnitTest]
    public async Task OgcMapsEndpoints_BuildDatasetMetadataAsync_RefusedLayerByFieldMask_IsExcludedFromExtent()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-refused",
                "refused_extent",
                MetadataV2ObjectType.FeatureDataset,
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    Bbox = new MetadataV2Bbox { West = 10, South = 20, East = 30, North = 40 },
                })
            .AddStorageBinding("bind-refused", "res-refused", "public.refused_extent", storageLayerId: 3)
            .AddService("svc-maps", "maps", protocols: ["OGC-API-Maps"])
            .AddPublication("pub-refused", "svc-maps", "res-refused", layerIndex: 3, storageBindingId: "bind-refused")
            .BuildProvider();

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(AllowAllEvaluator())
            .AddSingleton(maskSource)
            .AddLogging()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var method = typeof(OgcMapsEndpoints).GetMethod(
            "BuildDatasetMetadataAsync",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var task = (Task)method!.Invoke(null, [context])!;
        await task;
        var tuple = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var extent = tuple.GetType().GetField("Item1")!.GetValue(tuple);

        extent.Should().BeNull();
        await maskSource.Received().ResolveAsync(
            Arg.Is<MetadataV2Object>(resource => resource.Metadata.Id == "res-refused"),
            Arg.Any<CancellationToken>());
    }

    private static IAccessPolicyEvaluator AllowAllEvaluator()
    {
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Honua.Core.Features.Security.Domain.AccessDecision.Allowed());
        return evaluator;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Maps.Handlers;
using Honua.Protocols.Ogc.Api.Maps.Models;
using Honua.Protocols.Ogc.Api.Tiles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests;

[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.OgcApiTiles, TestProtocols.OgcApiMaps)]
public sealed class Wave3RefusedLayerMappingTests
{
    [UnitTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task OgcFeaturesGetCollection_WithRefusedLayer_Returns403()
    {
        var graph = BuildGraph(ServiceProtocols.OgcFeatures, "items");
        var masks = CreateRefusingMasks();
        var context = BuildContext(graph, masks);
        context.Request.RouteValues["collectionId"] = "items";
        var method = typeof(Honua.Protocols.Ogc.Api.Features.CollectionsEndpoints).GetMethod("HandleGetCollection", BindingFlags.Static | BindingFlags.NonPublic)!;

        var task = (Task<IResult>)method.Invoke(null,
        [
            "items",
            context,
            null,
            graph,
            Substitute.For<IFeatureReader>(),
            Substitute.For<ICrsRegistry>(),
            Substitute.For<ICoordinateTransformService>(),
            NullLogger<OgcFeaturesEndpoints.OgcFeaturesEndpointsLog>.Instance
        ])!;
        var result = await task;
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden, "body={0}", ReadBody(context));
        await masks.Received().ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/queryables")]
    public async Task OgcFeaturesGetQueryables_WithRefusedLayer_Returns403()
    {
        var graph = BuildGraph(ServiceProtocols.OgcFeatures, "items");
        var masks = CreateRefusingMasks();
        var context = BuildContext(graph, masks);
        context.Request.RouteValues["collectionId"] = "items";
        var method = typeof(Honua.Protocols.Ogc.Api.Features.CollectionsEndpoints).GetMethod("HandleGetQueryables", BindingFlags.Static | BindingFlags.NonPublic)!;

        var task = (Task<IResult>)method.Invoke(null,
        [
            "items",
            context,
            null,
            NullLogger<OgcFeaturesEndpoints.OgcFeaturesEndpointsLog>.Instance
        ])!;
        var result = await task;
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden, "body={0}", ReadBody(context));
        await masks.Received().ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task OgcTilesGetCollectionTile_WithRefusedLayer_Returns403()
    {
        var graph = BuildGraph(ServiceProtocols.OgcApiTiles, "tiles_col");
        var masks = CreateRefusingMasks();
        var context = BuildContext(graph, masks);
        context.Request.Headers.Accept = "application/vnd.mapbox-vector-tile";
        var tileProvider = Substitute.For<ITileProvider>();
        var matrixRegistry = new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions());
        var method = typeof(TilesEndpoints).GetMethod("HandleGetCollectionTile", BindingFlags.Static | BindingFlags.NonPublic)!;

        var task = (Task<IResult>)method.Invoke(null,
        [
            "7",
            "WebMercatorQuad",
            "0",
            0,
            0,
            context,
            graph,
            tileProvider,
            Options.Create(new TileOptions()),
            Options.Create(new LimitsOptions()),
            matrixRegistry
        ])!;
        var result = await task;
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden, "body={0}", ReadBody(context));
        await masks.Received().ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task OgcMapsRenderCollectionMap_WithRefusedLayer_Returns403()
    {
        var graph = BuildGraph(ServiceProtocols.OgcApiMaps, "maps_col");
        var context = BuildContext(graph, masks: null);
        context.Request.Headers.Accept = "image/png";
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderCollectionMapAsync(7, Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns<RasterResult>(_ => throw new ResourceAccessDeniedException());
        var handler = new OgcMapsRenderingHandler(
            graph, renderer, Substitute.For<IOgcStyleProjection>(), NullLogger<OgcMapsRenderingHandler>.Instance);

        var result = await handler.RenderCollectionMapAsync(
            new RequestedMapCollection(7), new OgcMapRequest { Width = 64, Height = 64, Bbox = "-10,-10,10,10" }, context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await renderer.Received().RenderCollectionMapAsync(7, Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>());
    }

    private static IFieldMaskSource CreateRefusingMasks()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<ImmutableArray<string>>(_ => throw new ResourceAccessDeniedException());
        return masks;
    }

    private static TestMetadataV2GraphProvider BuildGraph(string protocol, string name) =>
        new TestMetadataV2GraphBuilder()
            .AddResource(
                $"res-{name}",
                name,
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding($"bind-{name}", $"res-{name}", name, storageLayerId: 7)
            .AddService("svc-ogc", "ogc-svc", protocols: [protocol], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication($"pub-{name}", "svc-ogc", $"res-{name}", layerIndex: 7, serviceLocalId: name, storageBindingId: $"bind-{name}")
            .BuildProvider();

    private static DefaultHttpContext BuildContext(IMetadataV2GraphProvider graph, IFieldMaskSource? masks)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(graph);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("default");
        tenant.RequireTenantId(out Arg.Any<string>(), out Arg.Any<string?>())
            .Returns(call =>
            {
                call[0] = "default";
                call[1] = null;
                return true;
            });
        services.AddSingleton(tenant);
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        if (masks is not null)
        {
            services.AddSingleton(masks);
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Headers.Accept = "application/json";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string ReadBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return reader.ReadToEnd();
    }
}

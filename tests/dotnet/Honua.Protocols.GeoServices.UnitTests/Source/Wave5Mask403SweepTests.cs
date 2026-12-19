// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.Catalog;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.GeoServices.UnitTests;

public sealed class Wave5Mask403SweepTests
{
    [UnitTest]
    public async Task GeoservicesCatalog_BuildServiceDirectoryProjection_RefusedLayerByFieldMask_OmitsService()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-refused", "refused_parcels", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-refused", "res-refused", "public.refused_parcels", storageLayerId: 4)
            .AddService("svc-refused", "refused", protocols: [ServiceProtocols.FeatureServer])
            .AddPublication(
                "pub-refused",
                "svc-refused",
                "res-refused",
                layerIndex: 0,
                storageBindingId: "bind-refused",
                publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .BuildProvider();

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var rasterStore = Substitute.For<IRasterStore>();
        var licenseProvider = Substitute.For<ILicenseStatusProvider>();
        licenseProvider.GetCurrentStatus().Returns(
            new LicenseStatus(HonuaEdition.Community, IsValid: true, ExpiresAt: null, LicensedTo: null));
        var configuration = new ConfigurationBuilder().Build();

        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(AllowAllEvaluator())
            .AddSingleton(maskSource)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");

        var projection = await GeoservicesCatalogEndpoints.BuildServiceDirectoryProjectionAsync(
            context,
            graphProvider,
            rasterStore,
            licenseProvider,
            NullLogger.Instance);

        projection.Entries.Should().BeEmpty();
        projection.AccessStatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await maskSource.Received().ResolveAsync(
            Arg.Is<MetadataV2Object>(resource => resource.Metadata.Id == "res-refused"),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task MapServerHandleTile_RefusedLayerByFieldMask_Returns403Forbidden()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-refused",
                "refused_map",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] }
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.WebMercator,
                    Bbox = new MetadataV2Bbox { West = 0, South = 0, East = 100, North = 100 },
                })
            .AddStorageBinding("bind-refused", "res-refused", "public.refused_map", storageLayerId: 8)
            .AddService("svc-map", "refusedmap", protocols: [ServiceProtocols.MapServer])
            .AddPublication(
                "pub-refused",
                "svc-map",
                "res-refused",
                layerIndex: 0,
                storageBindingId: "bind-refused",
                publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .BuildProvider();

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var snapshot = await graphProvider.GetCurrentAsync(CancellationToken.None);
        var routeValidator = Substitute.For<IRouteParameterValidator>();
        routeValidator.ValidateServiceId(Arg.Any<HttpContext>())
            .Returns(ValidationResult<string>.Success("refusedmap"));

        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async("refusedmap", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(snapshot.Graph.Services[0], snapshot));
        resourceValidator.ValidateServiceV2Async("refusedmap", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(snapshot.Graph.Services[0], snapshot));

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(routeValidator)
            .AddSingleton(resourceValidator)
            .AddSingleton(Options.Create(new LimitsOptions()))
            .AddSingleton(AllowAllEvaluator())
            .AddSingleton(maskSource)
            .AddLogging()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.RouteValues["serviceId"] = "refusedmap";
        context.Request.RouteValues["z"] = "1";
        context.Request.RouteValues["y"] = "0";
        context.Request.RouteValues["x"] = "0";

        var method = typeof(MapServerEndpoints).GetMethod(
            "HandleTile",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var task = (Task<IResult>)method!.Invoke(null, [context])!;
        var result = await task;

        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    private static IAccessPolicyEvaluator AllowAllEvaluator()
    {
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Honua.Core.Features.Security.Domain.AccessDecision.Allowed());
        return evaluator;
    }
}

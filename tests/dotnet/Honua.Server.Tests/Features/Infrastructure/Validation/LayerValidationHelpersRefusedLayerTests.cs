// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Validation;

[Protocol(ProtocolNames.TestQuality)]
public sealed class LayerValidationHelpersRefusedLayerTests
{
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_SharedLayerIndexWithRefusedCandidate_SelectsReadableWithoutConflict()
    {
        var graph = BuildSharedIndexGraph();
        var context = BuildHttpContext(graph, refusedResourceId: "res-refused");

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 0,
            LayerValidationHelpers.ValidationProtocol.OgcFeatures,
            AccessScope.Read);

        result.IsValid.Should().BeTrue();
        result.Service!.Metadata.Id.Should().Be("svc-readable");
        result.Resource!.Metadata.Id.Should().Be("res-readable");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task EvaluateLayerReadAccessV2_FieldMaskRefusedLayer_ReturnsForbidden()
    {
        var graph = BuildSingleLayerGraph();
        var context = BuildHttpContext(graph, refusedResourceId: "res-refused");

        var result = await LayerValidationHelpers.EvaluateLayerReadAccessV2Async(
            context,
            layerId: 0,
            requiredProtocol: null,
            CancellationToken.None);

        result.NotFound.Should().BeFalse();
        result.Decision.IsAllowed.Should().BeFalse();
        result.Decision.RequiresAuthentication.Should().BeFalse();
        result.Resource.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollectionWithAccessV2_SharedStorageIdRefusedRequiredProtocolAndReadableOtherProtocol_SelectsRequiredProtocol()
    {
        var graph = AllowAnonymous(new TestMetadataV2GraphBuilder()
            .AddService("svc-ogc", "ogc-svc", protocols: [ServiceProtocols.OgcFeatures])
            .AddService("svc-other", "other-svc", protocols: [ServiceProtocols.FeatureServer])
            .AddResource("res-refused", "refused-resource")
            .AddResource("res-readable", "readable-resource")
            .AddStorageBinding("bind-refused", "res-refused", "public.refused", storageLayerId: 0)
            .AddStorageBinding("bind-readable", "res-readable", "public.readable", storageLayerId: 0)
            .AddPublication("pub-refused", "svc-ogc", "res-refused", null, 0, "bind-refused", null, MetadataV2LayerType.OgcCollection)
            .AddPublication("pub-readable", "svc-other", "res-readable", null, 0, "bind-readable", null, MetadataV2LayerType.Custom)
            .Build());
        var context = BuildHttpContext(graph, refusedResourceId: "res-refused");

        var result = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            collectionId: "0",
            requiredProtocol: ServiceProtocols.OgcFeatures,
            preferExactPublicationId: true,
            preferAdvertisedCollectionId: true,
            cancellationToken: CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Service!.Metadata.Id.Should().Be("svc-ogc");
        result.Resource!.Metadata.Id.Should().Be("res-refused");
    }

    private static MetadataV2Graph BuildSharedIndexGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-refused", "svc-a", protocols: [ServiceProtocols.FeatureServer])
            .AddService("svc-readable", "svc-b", protocols: [ServiceProtocols.FeatureServer])
            .AddResource("res-refused", "refused-resource")
            .AddResource("res-readable", "readable-resource")
            .AddStorageBinding("bind-refused", "res-refused", "public.refused", storageLayerId: 10)
            .AddStorageBinding("bind-readable", "res-readable", "public.readable", storageLayerId: 11)
            .AddPublication("pub-refused", "svc-refused", "res-refused", null, 0, "bind-refused", null, MetadataV2LayerType.OgcCollection)
            .AddPublication("pub-readable", "svc-readable", "res-readable", null, 0, "bind-readable", null, MetadataV2LayerType.OgcCollection)
            .Build();
        return AllowAnonymous(graph);
    }

    private static MetadataV2Graph BuildSingleLayerGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-refused", "svc-a", protocols: [ServiceProtocols.FeatureServer])
            .AddResource("res-refused", "refused-resource")
            .AddStorageBinding("bind-refused", "res-refused", "public.refused", storageLayerId: 10)
            .AddPublication("pub-refused", "svc-refused", "res-refused", null, 0, "bind-refused", null, MetadataV2LayerType.OgcCollection)
            .Build();
        return AllowAnonymous(graph);
    }

    private static MetadataV2Graph AllowAnonymous(MetadataV2Graph graph) => graph with
    {
        Resources = graph.Resources
            .Select(resource => resource with { AccessPolicy = new AccessPolicy { AllowAnonymous = true } })
            .ToArray(),
    };

    private static DefaultHttpContext BuildHttpContext(MetadataV2Graph graph, string refusedResourceId)
    {
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessScope>())
            .Returns(AccessDecision.Allowed());

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<MetadataV2Object>(0).Metadata.Id == refusedResourceId
                ? Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException())
                : Task.FromResult(ImmutableArray<string>.Empty));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(evaluator);
        services.AddSingleton(masks);
        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity()),
        };
    }
}

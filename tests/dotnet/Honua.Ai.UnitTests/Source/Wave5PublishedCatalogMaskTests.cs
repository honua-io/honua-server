// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Ai.UnitTests;

public sealed class Wave5PublishedCatalogMaskTests
{
    [UnitTest]
    public async Task PublishedMetadataCatalogProjection_RefusedLayerByFieldMask_OmitsServiceFromCatalog()
    {
        var featureLayerType = Enum.GetValues<MetadataV2LayerType>()
            .Single(value => ServiceProtocols.IsPreferredPublicationType(ServiceProtocols.FeatureServer, value));
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-refused", "refused_layer", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-refused", "res-refused", "public.refused_layer", storageLayerId: 1)
            .AddService("svc-refused", "refused", protocols: [ServiceProtocols.FeatureServer])
            .AddPublication(
                "pub-refused",
                "svc-refused",
                "res-refused",
                layerIndex: 0,
                storageBindingId: "bind-refused",
                publicationType: featureLayerType)
            .BuildProvider();
        var snapshot = await graphProvider.GetCurrentAsync(CancellationToken.None);

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Honua.Core.Features.Security.Domain.AccessDecision.Allowed());

        var services = new ServiceCollection()
            .AddSingleton(evaluator)
            .AddSingleton(maskSource)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var listed = await PublishedMetadataCatalogProjection.ListReadableAsync(
            context, snapshot, CancellationToken.None);

        listed.Should().BeEmpty();
        await maskSource.Received().ResolveAsync(
            Arg.Is<MetadataV2Object>(resource => resource.Metadata.Id == "res-refused"),
            Arg.Any<CancellationToken>());
    }
}

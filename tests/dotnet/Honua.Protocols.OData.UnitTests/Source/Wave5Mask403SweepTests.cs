// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests;

public sealed class Wave5Mask403SweepTests
{
    [UnitTest]
    public void CreateODataFailure_ResourceAccessDeniedException_Returns403Forbidden()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/odata/Features";

        var result = ODataUtilityService.CreateODataFailure(
            context,
            new ResourceAccessDeniedException(),
            "An error occurred processing the OData request");

        var statusCode = (result as IStatusCodeHttpResult)?.StatusCode;
        statusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task ResolveVisibleODataPublicationsAsync_RefusedLayerByFieldMask_OmitsLayer()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-refused", "refused_layer", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-refused", "res-refused", "public.refused_layer", storageLayerId: 11)
            .AddService("svc-odata", "odata", protocols: [ODataProtocolConstants.ProtocolName])
            .AddPublication("pub-refused", "svc-odata", "res-refused", layerIndex: 11, storageBindingId: "bind-refused")
            .BuildProvider();

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Honua.Core.Features.Security.Domain.AccessDecision.Allowed());

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(evaluator)
            .AddSingleton(maskSource)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var visible = await ODataV2Lookups.ResolveVisibleODataPublicationsAsync(context, CancellationToken.None);

        visible.Should().BeEmpty();
        await maskSource.Received().ResolveAsync(
            Arg.Is<MetadataV2Object>(resource => resource.Metadata.Id == "res-refused"),
            Arg.Any<CancellationToken>());
    }
}

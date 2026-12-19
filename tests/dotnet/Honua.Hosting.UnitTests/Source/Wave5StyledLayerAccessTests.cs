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
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Hosting.UnitTests;

public sealed class Wave5StyledLayerAccessTests
{
    [UnitTest]
    public async Task StyledLayerAccess_RefusedResourceByFieldMask_DeniesReadAndOmitsFromListing()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-secret", "secret_parcels", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-secret", "res-secret", "public.secret_parcels", storageLayerId: 7)
            .AddService("svc-maps", "maps", protocols: ["OGC-API-Maps"])
            .AddPublication("pub-secret", "svc-maps", "res-secret", layerIndex: 0, storageBindingId: "bind-secret")
            .BuildProvider();

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(AccessDecision.Allowed());

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(evaluator)
            .AddSingleton(maskSource)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        const string styleId = "style-layer-7";
        var canRead = await StyledLayerAccess.CanReadAsync(context, styleId, CancellationToken.None);
        var readable = await StyledLayerAccess.ReadableAsync(
            context,
            [new OgcStyleSummary(styleId, "Secret Style")],
            CancellationToken.None);

        canRead.Should().BeFalse();
        readable.Should().BeEmpty();
        await maskSource.Received().ResolveAsync(
            Arg.Is<MetadataV2Object>(resource => resource.Metadata.Id == "res-secret"),
            Arg.Any<CancellationToken>());
    }
}

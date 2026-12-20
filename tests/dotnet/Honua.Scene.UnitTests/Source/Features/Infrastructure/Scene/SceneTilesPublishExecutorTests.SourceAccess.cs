// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed partial class SceneTilesPublishExecutorTests
{
    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(null, null)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData(true, null)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, null)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ResolveSceneAccess_PublishedLayer_IsPublicOnlyWhenTheLayerIs(bool? layerAnonymous, bool? serviceAnonymous)
    {
        var layerPolicy = AnonymousPolicy(layerAnonymous);
        var servicePolicy = AnonymousPolicy(serviceAnonymous);
        var layerIsPublic = new AccessPolicyEvaluator()
            .Evaluate(new ClaimsPrincipal(new ClaimsIdentity()), layerPolicy, servicePolicy).IsAllowed;

        var (isPublic, requiresAuth, _) = SceneTilesPublishExecutor.ResolveSceneAccess(layerPolicy, [servicePolicy]);

        isPublic.Should().Be(layerIsPublic);
        requiresAuth.Should().Be(!layerIsPublic);
    }

    [UnitTest]
    public void ResolveSceneAccess_OneOfSeveralServicesRequiresSignIn_RequiresAuthentication()
    {
        var (isPublic, requiresAuth, _) = SceneTilesPublishExecutor.ResolveSceneAccess(
            layerAccessPolicy: null,
            [AnonymousPolicy(true), null]);

        isPublic.Should().BeFalse();
        requiresAuth.Should().BeTrue();
    }

    private static AccessPolicy? AnonymousPolicy(bool? allowAnonymous)
        => allowAnonymous is { } allowed ? new AccessPolicy { AllowAnonymous = allowed } : null;
}

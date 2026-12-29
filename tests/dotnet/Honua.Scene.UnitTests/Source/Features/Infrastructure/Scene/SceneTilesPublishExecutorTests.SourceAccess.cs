// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Scene;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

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

    [UnitTest]
    public async Task Execute_TenantScopedResource_IsRefusedBeforeReadingFeatures()
    {
        var graph = BuildSceneGraph();
        var resource = graph.Objects[0] with
        {
            Metadata = graph.Objects[0].Metadata with { Tenant = "tenant-a" }
        };
        _metadataProvider.SetGraph(graph with { Objects = [resource] });
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.SourceLayerRestricted);
        _featureSource.StreamInvocationCount.Should().Be(0);
    }

    [UnitTest]
    public async Task Execute_ResourceWithPolicyIds_IsRefusedBeforeReadingFeatures()
    {
        var graph = BuildSceneGraph();
        var resource = graph.Objects[0] with { PolicyIds = ["policy-read-1"] };
        _metadataProvider.SetGraph(graph with { Objects = [resource] });
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.SourceLayerRestricted);
        _featureSource.StreamInvocationCount.Should().Be(0);
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData("Buildings")]
    [InlineData("*")]
    public async Task Execute_LayerNamedByRowFilterPolicy_IsRefusedBeforeReadingFeatures(string policyLayer)
    {
        var rowPolicies = Substitute.For<IRlsPolicyStore>();
        rowPolicies.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(
            [new RlsPolicy { Role = "viewer", Service = "*", Layer = policyLayer, Attribute = "name", ClaimType = "region" }]);

        await AssertSourceLayerRefusedAsync(new ServiceCollection().AddSingleton(rowPolicies));
    }

    [UnitTest]
    public async Task Execute_LayersOfTheDatasetShowDifferentRows_IsRefusedBeforeReadingFeatures()
    {
        _metadataProvider.SetGraph(PublishAs(BuildSceneGraph(), null, "name = 'open'"));
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.SourceLayerRestricted).And.Contain("different filters");
        _featureSource.StreamInvocationCount.Should().Be(0);
    }

    [UnitTest]
    public async Task Execute_LayersOfTheDatasetShowTheSameRows_ReadsAsOneOfThem()
    {
        _metadataProvider.SetGraph(PublishAs(BuildSceneGraph(), "name = 'open'", "name = 'open'"));
        _featureSource.Features = SamplePolygons();

        await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        _featureSource.LastLayer!.PublishedLayer!.PermanentFilter!.Expression.Should().Be("name = 'open'");
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(null, "name = 'open'")]
    [InlineData("name = 'open'", null)]
    public async Task Execute_PrimaryLayerIsWithdrawn_IsRefusedBeforeReadingFeatures(string? primaryFilter, string? otherFilter)
    {
        var graph = PublishAs(BuildSceneGraph(), primaryFilter, otherFilter);
        var primary = graph.Publications[0];
        var withdrawn = primary with { IsPrimary = true, Status = primary.Status with { Lifecycle = MetadataV2LifecycleStatus.Retired } };
        _metadataProvider.SetGraph(graph with { Publications = [withdrawn, graph.Publications[1]] });
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        _featureSource.StreamInvocationCount.Should().Be(0);
    }

    private static MetadataV2Graph PublishAs(MetadataV2Graph graph, params string?[] layerFilters) => graph with
    {
        Services = [new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc", Name = "svc" } }],
        Publications =
        [
            .. layerFilters.Select((filter, index) => new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata { Id = $"layer-{index}", Name = $"layer-{index}" },
                ServiceId = "svc",
                ResourceId = graph.Resources[0].Metadata.Id,
                LayerIndex = index,
                PermanentFilter = filter is null ? null : new MetadataV2PermanentFilter { Expression = filter },
            }),
        ],
    };

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData("buildings")]
    [InlineData("*")]
    public async Task Execute_LayerNamedByFieldMaskPolicy_IsRefusedBeforeReadingFeatures(string policyLayer)
    {
        var fieldMasks = Substitute.For<IFieldMaskPolicyStore>();
        fieldMasks.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(
            [new FieldMaskPolicy { Role = "viewer", Service = "*", Layer = policyLayer, Attribute = "name" }]);

        await AssertSourceLayerRefusedAsync(new ServiceCollection().AddSingleton(fieldMasks));
    }

    [UnitTest]
    public async Task Execute_PolicyNamesAnotherLayer_GeneratesScene()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();
        var fieldMasks = Substitute.For<IFieldMaskPolicyStore>();
        fieldMasks.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(
            [new FieldMaskPolicy { Role = "viewer", Service = "*", Layer = "Parcels", Attribute = "owner" }]);
        await using var services = new ServiceCollection().AddSingleton(fieldMasks).BuildServiceProvider();

        await BuildExecutor(services).RunDirectAsync(BuildIntent(sceneId: "unrestricted"), CancellationToken.None);

        _registration.Records.Should().ContainSingle(record => record.Id == "unrestricted");
    }

    private async Task AssertSourceLayerRefusedAsync(IServiceCollection policyServices)
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();
        await using var services = policyServices.BuildServiceProvider();

        var act = () => BuildExecutor(services).RunDirectAsync(BuildIntent(), CancellationToken.None);

        (await act.Should().ThrowAsync<ValidationException>())
            .Which.Message.Should().StartWith(SceneGenerationErrorCodes.SourceLayerRestricted);
        _featureSource.StreamInvocationCount.Should().Be(0);
        _registration.Records.Should().BeEmpty();
    }

    private SceneTilesPublishExecutor BuildExecutor(IServiceProvider services)
        => new(
            _featureSource,
            _metadataProvider,
            new TestHostEnvironment(),
            Options.Create(new SceneGenerationServerOptions { OutputRoot = _outputRoot }),
            NullLogger<SceneTilesPublishExecutor>.Instance,
            SceneJobTestSupport.CreateBudget(),
            services,
            _registration);

    private static AccessPolicy? AnonymousPolicy(bool? allowAnonymous)
        => allowAnonymous is { } allowed ? new AccessPolicy { AllowAnonymous = allowed } : null;
}

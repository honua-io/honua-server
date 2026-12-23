// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerSecondaryLayerAuthorizationTests
{
    private const int StorageLayerId = 7;

    private const string ReaderRole = "terrain-reader";

    [UnitTheory]
    [InlineData(null, ReaderRole)]
    [InlineData(ReaderRole, null)]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_UnpublishedRastersShareAStorageLayerId_RequiresAccessToEach(string? firstRole, string? secondRole)
    {
        using var services = CreateServices(
            (MetadataV2ObjectType.RasterDataset, firstRole),
            (MetadataV2ObjectType.RasterDataset, secondRole));

        (await AuthorizeAnonymousAsync(services)).Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData(MetadataV2ObjectType.RasterDataset, MetadataV2ObjectType.FeatureDataset)]
    [InlineData(MetadataV2ObjectType.FeatureDataset, MetadataV2ObjectType.RasterDataset)]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_RestrictedFeaturesShareTheStorageLayerId_DoNotHideAnOpenRaster(
        MetadataV2ObjectType first, MetadataV2ObjectType second)
    {
        using var services = CreateServices((first, RoleFor(first)), (second, RoleFor(second)));

        (await AuthorizeAnonymousAsync(services)).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_RestrictedRasterSharesItsNumberWithAnOpenFeatureLayer_RequiresTheRasterPolicy()
    {
        using var services = CreatePublishedServices(
            (MetadataV2ObjectType.FeatureDataset, null),
            (MetadataV2ObjectType.RasterDataset, ReaderRole));

        (await AuthorizeAnonymousAsync(services)).Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_OpenRasterSharesItsNumberWithARestrictedFeatureLayer_IsAllowed()
    {
        using var services = CreatePublishedServices(
            (MetadataV2ObjectType.FeatureDataset, ReaderRole),
            (MetadataV2ObjectType.RasterDataset, null));

        (await AuthorizeAnonymousAsync(services)).Should().BeNull();
    }

    [UnitTheory]
    [InlineData(null, ReaderRole)]
    [InlineData(ReaderRole, null)]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_OneOfTwoPublishedRastersIsRestricted_RequiresAccessToBoth(
        string? firstRole, string? secondRole)
    {
        using var services = CreatePublishedServices(
            (MetadataV2ObjectType.RasterDataset, firstRole),
            (MetadataV2ObjectType.RasterDataset, secondRole));

        (await AuthorizeAnonymousAsync(services)).Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_BothPublishedRastersAreOpen_IsAllowed()
    {
        using var services = CreatePublishedServices(
            (MetadataV2ObjectType.RasterDataset, null),
            (MetadataV2ObjectType.RasterDataset, null));

        (await AuthorizeAnonymousAsync(services)).Should().BeNull();
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData(ReaderRole)]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_UnpublishedRasterSharesItsNumberWithAPublishedFeatureLayer_FollowsTheRasterPolicy(
        string? rasterRole)
    {
        var featureRole = rasterRole is null ? ReaderRole : null;
        using var services = BuildServices(CreateGraph(
                (MetadataV2ObjectType.FeatureDataset, featureRole), (MetadataV2ObjectType.RasterDataset, rasterRole))
            .AddService("features", "features", protocols: [ServiceProtocols.ImageServer], accessPolicy: PolicyFor(featureRole))
            .AddPublication("feature-layer", "features", "first", layerIndex: 0, storageBindingId: "first-binding"));

        var refusal = await AuthorizeAnonymousAsync(services);

        (refusal is null).Should().Be(rasterRole is null);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_UnpublishedRasterWithoutAPolicy_DoesNotUseTheFeatureServicePolicy()
    {
        using var services = BuildServices(new TestMetadataV2GraphBuilder()
            .AddResource("first", "first", MetadataV2ObjectType.FeatureDataset, accessPolicy: PolicyFor(null))
            .AddResource("second", "second", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("first-binding", "first", "first", storageLayerId: StorageLayerId)
            .AddStorageBinding("second-binding", "second", "second", storageLayerId: StorageLayerId)
            .AddService("features", "features", protocols: [ServiceProtocols.ImageServer], accessPolicy: PolicyFor(null))
            .AddPublication("feature-layer", "features", "first", layerIndex: 0, storageBindingId: "first-binding"));

        (await AuthorizeAnonymousAsync(services)).Should().NotBeNull();
    }

    private static string? RoleFor(MetadataV2ObjectType type) => type == MetadataV2ObjectType.RasterDataset ? null : ReaderRole;

    private static AccessPolicy PolicyFor(string? role)
        => role is null ? new() { AllowAnonymous = true } : new() { AllowAnonymous = false, AllowedRoles = [role] };

    private static Task<IResult?> AuthorizeAnonymousAsync(ServiceProvider services)
        => ImageServerCatalogSecurity.AuthorizeSecondaryLayerReadAsync(
            new DefaultHttpContext { RequestServices = services }, StorageLayerId, CancellationToken.None);

    private static ServiceProvider CreateServices(
        (MetadataV2ObjectType Type, string? Role) first,
        (MetadataV2ObjectType Type, string? Role) second)
        => BuildServices(CreateGraph(first, second));

    private static ServiceProvider CreatePublishedServices(
        (MetadataV2ObjectType Type, string? Role) first,
        (MetadataV2ObjectType Type, string? Role) second)
        => BuildServices(CreateGraph(first, second)
            .AddService("a-first", "a-first", protocols: [ServiceProtocols.ImageServer], accessPolicy: PolicyFor(first.Role))
            .AddService("b-second", "b-second", protocols: [ServiceProtocols.ImageServer], accessPolicy: PolicyFor(second.Role))
            .AddPublication("first-layer", "a-first", "first", layerIndex: 0, storageBindingId: "first-binding")
            .AddPublication("second-layer", "b-second", "second", layerIndex: 0, storageBindingId: "second-binding"));

    private static TestMetadataV2GraphBuilder CreateGraph(
        (MetadataV2ObjectType Type, string? Role) first,
        (MetadataV2ObjectType Type, string? Role) second)
        => new TestMetadataV2GraphBuilder()
            .AddResource("first", "first", first.Type, accessPolicy: PolicyFor(first.Role))
            .AddResource("second", "second", second.Type, accessPolicy: PolicyFor(second.Role))
            .AddStorageBinding("first-binding", "first", "first", storageLayerId: StorageLayerId)
            .AddStorageBinding("second-binding", "second", "second", storageLayerId: StorageLayerId);

    private static ServiceProvider BuildServices(TestMetadataV2GraphBuilder graph)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddValidationServices();
        services.AddSingleton<IMetadataV2GraphProvider>(graph.BuildProvider());
        return services.BuildServiceProvider();
    }
}

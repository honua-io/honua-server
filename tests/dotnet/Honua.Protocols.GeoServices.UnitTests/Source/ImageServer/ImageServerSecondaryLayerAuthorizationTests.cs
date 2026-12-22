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

    private static readonly AccessPolicy Open = new() { AllowAnonymous = true };
    private static readonly AccessPolicy Restricted = new() { AllowAnonymous = false, AllowedRoles = ["terrain-reader"] };

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_UnpublishedRastersShareAStorageLayerId_RequiresAccessToEach(bool openFirst)
    {
        using var services = CreateServices(
            (MetadataV2ObjectType.RasterDataset, openFirst ? Open : Restricted),
            (MetadataV2ObjectType.RasterDataset, openFirst ? Restricted : Open));

        (await AuthorizeAnonymousAsync(services)).Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.Query)]
    public async Task AuthorizeSecondaryLayerReadAsync_RestrictedFeaturesShareTheStorageLayerId_DoNotHideAnOpenRaster(bool rasterFirst)
    {
        var raster = (MetadataV2ObjectType.RasterDataset, Open);
        var features = (MetadataV2ObjectType.FeatureDataset, Restricted);
        using var services = rasterFirst ? CreateServices(raster, features) : CreateServices(features, raster);

        (await AuthorizeAnonymousAsync(services)).Should().BeNull();
    }

    private static Task<IResult?> AuthorizeAnonymousAsync(ServiceProvider services)
        => ImageServerCatalogSecurity.AuthorizeSecondaryLayerReadAsync(
            new DefaultHttpContext { RequestServices = services }, StorageLayerId, CancellationToken.None);

    private static ServiceProvider CreateServices(
        (MetadataV2ObjectType Type, AccessPolicy Policy) first,
        (MetadataV2ObjectType Type, AccessPolicy Policy) second)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddValidationServices();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphBuilder()
            .AddResource("first", "first", first.Type, accessPolicy: first.Policy)
            .AddResource("second", "second", second.Type, accessPolicy: second.Policy)
            .AddStorageBinding("first-binding", "first", "first", storageLayerId: StorageLayerId)
            .AddStorageBinding("second-binding", "second", "second", storageLayerId: StorageLayerId)
            .BuildProvider());
        return services.BuildServiceProvider();
    }
}

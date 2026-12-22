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

    private static string? RoleFor(MetadataV2ObjectType type) => type == MetadataV2ObjectType.RasterDataset ? null : ReaderRole;

    private static AccessPolicy PolicyFor(string? role)
        => role is null ? new() { AllowAnonymous = true } : new() { AllowAnonymous = false, AllowedRoles = [role] };

    private static Task<IResult?> AuthorizeAnonymousAsync(ServiceProvider services)
        => ImageServerCatalogSecurity.AuthorizeSecondaryLayerReadAsync(
            new DefaultHttpContext { RequestServices = services }, StorageLayerId, CancellationToken.None);

    private static ServiceProvider CreateServices(
        (MetadataV2ObjectType Type, string? Role) first,
        (MetadataV2ObjectType Type, string? Role) second)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddValidationServices();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphBuilder()
            .AddResource("first", "first", first.Type, accessPolicy: PolicyFor(first.Role))
            .AddResource("second", "second", second.Type, accessPolicy: PolicyFor(second.Role))
            .AddStorageBinding("first-binding", "first", "first", storageLayerId: StorageLayerId)
            .AddStorageBinding("second-binding", "second", "second", storageLayerId: StorageLayerId)
            .BuildProvider());
        return services.BuildServiceProvider();
    }
}

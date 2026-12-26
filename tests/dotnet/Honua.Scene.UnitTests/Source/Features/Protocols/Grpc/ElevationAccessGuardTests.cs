// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Scene.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class ElevationAccessGuardTests
{
    [UnitTest]
    public async Task EnforceReadAccessAsync_ElevationDisabled_ThrowsNotFound()
    {
        var context = CreateCallContext(ServiceProtocols.ImageServer);

        var act = () => ElevationAccessGuard.EnforceReadAccessAsync(context, layerId: 1, CancellationToken.None);

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.NotFound);
        exception.Which.Status.Detail.Should().Contain("not enabled");
    }

    [UnitTest]
    public async Task EnforceReadAccessAsync_ElevationEnabled_ReturnsTheResource()
    {
        var context = CreateCallContext(ServiceProtocols.Elevation);

        var authorized = await ElevationAccessGuard.EnforceReadAccessAsync(context, layerId: 1, CancellationToken.None);

        authorized.Resource.Metadata.Id.Should().Be("dem");
        authorized.StorageLayerId.Should().Be(1);
    }

    [UnitTest]
    public async Task EnforceReadAccessAsync_DistinctStorageLayerBinding_ReturnsResolvedStorageLayerId()
    {
        var context = CreateCallContext(ServiceProtocols.Elevation, storageLayerId: 42);

        var authorized = await ElevationAccessGuard.EnforceReadAccessAsync(context, layerId: 1, CancellationToken.None);

        authorized.Resource.Metadata.Id.Should().Be("dem");
        authorized.StorageLayerId.Should().Be(42);
    }

    [UnitTest]
    public async Task EnforceReadAccessAsync_ElevationDisabledOnTheLayer_ThrowsNotFound()
    {
        var context = CreateCallContext(ServiceProtocols.Elevation, disabledOnLayer: ServiceProtocols.Elevation);

        var act = () => ElevationAccessGuard.EnforceReadAccessAsync(context, layerId: 1, CancellationToken.None);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnforceReadAccessAsync_NumberSharedWithFeatures_IsAnsweredForTheRaster(bool rasterFirst)
    {
        var readable = CreateSharedNumberContext(rasterFirst, isRasterOpen: true);
        var hidden = CreateSharedNumberContext(rasterFirst, isRasterOpen: false);

        var authorized = await ElevationAccessGuard.EnforceReadAccessAsync(readable, layerId: 1, CancellationToken.None);
        var refused = () => ElevationAccessGuard.EnforceReadAccessAsync(hidden, layerId: 1, CancellationToken.None);

        authorized.Resource.Metadata.Id.Should().Be("dem");
        (await refused.Should().ThrowAsync<RpcException>()).Which.StatusCode
            .Should().BeOneOf(StatusCode.Unauthenticated, StatusCode.PermissionDenied, StatusCode.NotFound);
    }

    private static TestServerCallContext CreateSharedNumberContext(bool rasterFirst, bool isRasterOpen)
    {
        var builder = new TestMetadataV2GraphBuilder().AddService("imagery", "imagery", protocols: [ServiceProtocols.Elevation]);
        foreach (var isRaster in new[] { rasterFirst, !rasterFirst })
        {
            var id = isRaster ? "dem" : "parcels";
            builder
                .AddResource(
                    id,
                    id,
                    isRaster ? MetadataV2ObjectType.RasterDataset : MetadataV2ObjectType.FeatureDataset,
                    accessPolicy: isRaster == isRasterOpen ? new AccessPolicy { AllowAnonymous = true } : new AccessPolicy { AllowedRoles = ["owner"] })
                .AddStorageBinding($"{id}-binding", id, id, storageLayerId: 1)
                .AddPublication($"{id}-publication", "imagery", id, layerIndex: isRaster ? 7 : 1);
        }

        return ContextFor(builder.BuildProvider());
    }

    private static TestServerCallContext CreateCallContext(string protocol, int storageLayerId = 1, string? disabledOnLayer = null)
    {
        var provider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "dem",
                "dem",
                MetadataV2ObjectType.RasterDataset,
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("dem-binding", "dem", "dem", storageLayerId: storageLayerId)
            .AddService("imagery", "imagery", protocols: [protocol])
            .AddPublication("dem-publication", "imagery", "dem", layerIndex: 1, isPrimary: true)
            .BuildProvider();
        if (disabledOnLayer is not null)
        {
            var graph = provider.GetCurrentAsync().AsTask().GetAwaiter().GetResult().Graph;
            provider.SetGraph(graph with
            {
                Publications = [.. graph.Publications.Select(layer => layer with { DisabledProtocols = [disabledOnLayer] })]
            });
        }

        return ContextFor(provider);
    }

    private static TestServerCallContext ContextFor(TestMetadataV2GraphProvider provider)
    {
        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(provider)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity())
        };
        var context = new TestServerCallContext();
        context.UserState["__HttpContext"] = httpContext;
        return context;
    }

    private sealed class TestServerCallContext : ServerCallContext
    {
        private readonly Metadata _responseTrailers = new();

        protected override string MethodCore => "/geospatial.v1.ElevationService/GetElevation";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
        protected override Metadata RequestHeadersCore => new();
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => _responseTrailers;
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
            Task.CompletedTask;
    }
}

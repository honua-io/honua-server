// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Server.Features.Protocols.Zarr;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Protocol(TestProtocols.Zarr)]
public sealed class ZarrPublicationScopeTests
{
    [UnitTest]
    [SecurityTest]
    public async Task FindLayerProblemAsync_ServiceLocalLayerIndexOnly_Returns400BadRequest()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "raster", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("bind-1", "res-1", "data.zarr", storageLayerId: 42, storageType: MetadataV2StorageType.Zarr)
            .AddService("svc-1", "svc")
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: 7, storageBindingId: "bind-1")
            .BuildProvider();

        var context = CreateHttpContext(tenantId: null);
        var problem = await ZarrEndpoints.FindLayerProblemAsync(graph, context, layerId: 7);

        problem.Should().NotBeNull();
        await problem!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [SecurityTest]
    public async Task FindLayerProblemAsync_OtherTenantStorageLayer_Returns404NotFound()
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var graph = new MetadataV2Graph
        {
            Resources = [new() { Metadata = new() { Id = "res-b", Name = "b", Tenant = "tenant-b" }, Status = active, Type = MetadataV2ObjectType.RasterDataset }],
            StorageBindings = [new() { Metadata = new() { Id = "bind-b", Name = "bind-b", Tenant = "tenant-b" }, Status = active, ResourceId = "res-b", StorageLayerId = 42, StorageType = MetadataV2StorageType.Zarr }],
            Services = [new() { Metadata = new() { Id = "svc-b", Name = "svc-b", Tenant = "tenant-b" }, Status = active }],
            Publications = [new() { Metadata = new() { Id = "pub-b", Tenant = "tenant-b" }, Status = active, ServiceId = "svc-b", ResourceId = "res-b", StorageBindingId = "bind-b", LayerIndex = 0 }],
        };
        var provider = new TestMetadataV2GraphProvider(graph);

        var tenantAContext = CreateHttpContext("tenant-a");
        var tenantAProblem = await ZarrEndpoints.FindLayerProblemAsync(provider, tenantAContext, layerId: 42);
        tenantAProblem.Should().NotBeNull();
        await tenantAProblem!.ExecuteAsync(tenantAContext);
        tenantAContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var tenantBContext = CreateHttpContext("tenant-b");
        var tenantBProblem = await ZarrEndpoints.FindLayerProblemAsync(provider, tenantBContext, layerId: 42);
        tenantBProblem.Should().BeNull();
    }

    private static DefaultHttpContext CreateHttpContext(string? tenantId)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (tenantId is not null)
        {
            var tenant = Substitute.For<ITenantContext>();
            tenant.TenantId.Returns(tenantId);
            services.AddSingleton(tenant);
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        return context;
    }
}

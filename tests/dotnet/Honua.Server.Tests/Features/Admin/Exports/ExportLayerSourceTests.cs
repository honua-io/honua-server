// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin.Exports;

public sealed class ExportLayerSourceTests
{
    private const string ServiceName = "parcels";
    private const int LayerIndex = 0;

    private static readonly MetadataV2Bbox MovedExtent = new() { West = -157, South = 20, East = -155, North = 21 };

    [UnitTest]
    public async Task IsUnchangedAsync_OtherLayerExtentRefreshed_StaysUnchanged()
    {
        var (graphProvider, services) = CreateCatalog();
        var source = await OpenAsync(graphProvider, services);

        await RewriteAsync(graphProvider, graph => graph with
        {
            Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == "roads-resource" ? Refreshed(resource) : resource)]
        });

        (await source.IsUnchangedAsync(graphProvider, CancellationToken.None)).Should().BeTrue();
    }

    [UnitTest]
    public async Task IsUnchangedAsync_ExportedLayerExtentRefreshed_StaysUnchanged()
    {
        var (graphProvider, services) = CreateCatalog();
        var source = await OpenAsync(graphProvider, services);

        await RewriteAsync(graphProvider, graph => graph with
        {
            Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == "parcels-resource" ? Refreshed(resource) : resource)]
        });

        (await source.IsUnchangedAsync(graphProvider, CancellationToken.None)).Should().BeTrue();
    }

    [UnitTest]
    public async Task IsUnchangedAsync_ExportedLayerFieldsChanged_ReportsChanged()
    {
        var (graphProvider, services) = CreateCatalog();
        var source = await OpenAsync(graphProvider, services);

        await RewriteAsync(graphProvider, graph => graph with
        {
            Resources =
            [
                .. graph.Resources.Select(resource => resource.Metadata.Id == "parcels-resource"
                    ? resource with { SchemaFields = [new MetadataV2Field { Name = "owner", Type = MetadataV2FieldType.String }] }
                    : resource)
            ]
        });

        (await source.IsUnchangedAsync(graphProvider, CancellationToken.None)).Should().BeFalse();
    }

    private static MetadataV2Object Refreshed(MetadataV2Object resource) => resource with
    {
        Metadata = resource.Metadata with { UpdatedAt = DateTimeOffset.UtcNow },
        Spatial = (resource.Spatial ?? new MetadataV2ObjectSpatial()) with { Bbox = MovedExtent }
    };

    private static async Task RewriteAsync(TestMetadataV2GraphProvider graphProvider, Func<MetadataV2Graph, MetadataV2Graph> change)
    {
        var current = (await graphProvider.GetCurrentAsync()).Graph;
        graphProvider.SetGraph(change(current) with { Revision = current.Revision + 1 });
    }

    private static Task<ExportLayerSource> OpenAsync(TestMetadataV2GraphProvider graphProvider, IServiceProvider services)
        => ExportLayerSource.OpenAsync(graphProvider, services, ServiceName, LayerIndex, CancellationToken.None);

    private static (TestMetadataV2GraphProvider GraphProvider, IServiceProvider Services) CreateCatalog()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("parcels-resource", "parcels")
            .AddStorageBinding("parcels-binding", "parcels-resource", "public.parcels", storageLayerId: 41)
            .AddResource("roads-resource", "roads")
            .AddStorageBinding("roads-binding", "roads-resource", "public.roads", storageLayerId: 42)
            .AddService("parcels-service", ServiceName)
            .AddService("roads-service", "roads")
            .AddPublication("parcels-publication", "parcels-service", "parcels-resource", layerIndex: LayerIndex, storageBindingId: "parcels-binding")
            .AddPublication("roads-publication", "roads-service", "roads-resource", layerIndex: 0, storageBindingId: "roads-binding")
            .BuildProvider();
        var changeTracker = Substitute.For<IChangeTracker>();
        changeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(7L);
        var services = new ServiceCollection().AddSingleton(changeTracker).BuildServiceProvider();
        return (graphProvider, services);
    }
}

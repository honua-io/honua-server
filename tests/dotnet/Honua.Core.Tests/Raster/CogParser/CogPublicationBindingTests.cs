// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.CogParser;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Raster.CogParser;

public sealed class CogPublicationBindingTests
{
    [UnitTest]
    public void Resolve_WithTenantFilter_ResolvesSingleUnambiguousMatchingTenantPublication()
    {
        var snapshot = CreateTwoTenantSnapshot(storageLayerIdA: 5, storageLayerIdB: 6);

        CogPublicationBinding.Resolve(snapshot, 5, "tenant-a")!.Metadata.Id.Should().Be("pub-a");
        CogPublicationBinding.Resolve(snapshot, 5, "tenant-b").Should().BeNull();
        CogPublicationBinding.Resolve(snapshot, 5, tenantId: null).Should().BeNull();
        CogPublicationBinding.Resolve(snapshot, 6, "tenant-b")!.Metadata.Id.Should().Be("pub-b");
        CogPublicationBinding.Resolve(snapshot, 6, "tenant-a").Should().BeNull();
    }

    [UnitTest]
    public void Resolve_WithCrossTenantStorageLayerCollision_FailsClosedForAllTenants()
    {
        var snapshot = CreateTwoTenantSnapshot(storageLayerIdA: 5, storageLayerIdB: 5);

        CogPublicationBinding.Resolve(snapshot, 5, "tenant-a").Should().BeNull();
        CogPublicationBinding.Resolve(snapshot, 5, "tenant-b").Should().BeNull();
        CogPublicationBinding.Resolve(snapshot, 5, tenantId: null).Should().BeNull();
        CogPublicationBinding.Resolve(snapshot, 5).Should().BeNull();
    }

    [UnitTest]
    public void Resolve_TwoTenantsWithLayerZeroAndDistinctStorageIds_ResolvesOwnStorageIdAndFailsClosedOnIndex()
    {
        var graph = new MetadataV2Graph
        {
            Resources = [CreateTenantResource("a", "bind-a"), CreateTenantResource("b", "bind-b")],
            StorageBindings = [Binding("bind-a", "res-a", 10), Binding("bind-b", "res-b", 11)],
            Services = [CreateTenantService("a"), CreateTenantService("b")],
            Publications = [CreateTenantPublication("a", 0, "bind-a"), CreateTenantPublication("b", 0, "bind-b")]
        };
        var snapshot = new MetadataV2GraphSnapshot(graph, "test-two-tenant-zero", DateTimeOffset.UtcNow);

        CogPublicationBinding.Resolve(snapshot, 10, "tenant-a")!.Metadata.Id.Should().Be("pub-a");
        CogPublicationBinding.Resolve(snapshot, 10, "tenant-b").Should().BeNull();
        CogPublicationBinding.Resolve(snapshot, 11, "tenant-b")!.Metadata.Id.Should().Be("pub-b");
        CogPublicationBinding.Resolve(snapshot, 11, "tenant-a").Should().BeNull();
        CogPublicationBinding.Resolve(snapshot, 0, "tenant-a").Should().BeNull();
        CogPublicationBinding.Resolve(snapshot, 0, "tenant-b").Should().BeNull();
    }

    [UnitTest]
    public void Resolve_TwoServicesWithLayerZero_ResolvesByStorageIdAndFailsClosedOnAmbiguousIndex()
    {
        var snapshot = BuildTwoServiceRasterSnapshot();

        var first = CogPublicationBinding.Resolve(snapshot, 10);
        first.Should().NotBeNull();
        first!.Metadata.Id.Should().Be("pub-a");

        var second = CogPublicationBinding.Resolve(snapshot, 11);
        second.Should().NotBeNull();
        second!.Metadata.Id.Should().Be("pub-b");

        CogPublicationBinding.Resolve(snapshot, 0).Should().BeNull();
    }

    [UnitTest]
    public void Resolve_ExistingInstallWhereIndexEqualsStorageId_ResolvesMatchingPublication()
    {
        var snapshot = BuildSingleServiceSnapshot(layerIndex: 5, storageLayerId: 5);

        var resolved = CogPublicationBinding.Resolve(snapshot, 5);
        resolved.Should().NotBeNull();
        resolved!.Metadata.Id.Should().Be("pub-single");
    }

    [UnitTest]
    public void Resolve_LayerIndexThatIsNotAStorageId_ResolvesNothing()
    {
        var snapshot = BuildSingleServiceSnapshot(layerIndex: 2, storageLayerId: 20);

        CogPublicationBinding.Resolve(snapshot, 20)!.Metadata.Id.Should().Be("pub-single");
        CogPublicationBinding.Resolve(snapshot, 2).Should().BeNull();
        CogPublicationBinding.IsLayerIndexOnly(snapshot, 2).Should().BeTrue();
        CogPublicationBinding.IsLayerIndexOnly(snapshot, 20).Should().BeFalse();
        CogPublicationBinding.IsLayerIndexOnly(snapshot, 99).Should().BeFalse();
    }

    [UnitTest]
    public void Resolve_AmbiguousStorageId_FailsClosedWithoutFallingBackToLayerIndex()
    {
        var graph = new MetadataV2Graph
        {
            Services = [Service("svc-a"), Service("svc-b")],
            Resources = [Resource("res-a", "bind-a"), Resource("res-b", "bind-b")],
            StorageBindings = [Binding("bind-a", "res-a", 10), Binding("bind-b", "res-b", 10)],
            Publications =
            [
                Publication("pub-a", "a", layerIndex: 10),
                Publication("pub-b", "b", layerIndex: 1),
            ],
        };
        var snapshot = new MetadataV2GraphSnapshot(graph, "\"cog-ambiguous-storage\"", DateTimeOffset.UtcNow);

        CogPublicationBinding.Resolve(snapshot, 10).Should().BeNull();
    }

    private static MetadataV2GraphSnapshot CreateTwoTenantSnapshot(int storageLayerIdA, int storageLayerIdB)
    {
        var graph = new MetadataV2Graph
        {
            Resources = [CreateTenantResource("a", "bind-a"), CreateTenantResource("b", "bind-b")],
            StorageBindings = [Binding("bind-a", "res-a", storageLayerIdA), Binding("bind-b", "res-b", storageLayerIdB)],
            Services = [CreateTenantService("a"), CreateTenantService("b")],
            Publications = [CreateTenantPublication("a", 0, "bind-a"), CreateTenantPublication("b", 0, "bind-b")]
        };
        return new MetadataV2GraphSnapshot(graph, "test", DateTimeOffset.UtcNow);
    }

    private static MetadataV2Object CreateTenantResource(string key, string? bindingId = null) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"res-{key}", Name = key, Tenant = $"tenant-{key}" },
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        Type = MetadataV2ObjectType.RasterDataset,
        StorageBindingIds = bindingId is null ? [] : [bindingId],
        PrimaryStorageBindingId = bindingId
    };

    private static MetadataV2Service CreateTenantService(string key) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"svc-{key}", Name = $"svc-{key}", Tenant = $"tenant-{key}" },
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
    };

    private static MetadataV2Layer CreateTenantPublication(string key, int layerIndex, string? bindingId = null) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{key}", Tenant = $"tenant-{key}" },
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        ServiceId = $"svc-{key}",
        ResourceId = $"res-{key}",
        StorageBindingId = bindingId,
        LayerIndex = layerIndex,
        PublicationType = MetadataV2LayerType.EsriImageLayer
    };

    private static MetadataV2GraphSnapshot BuildTwoServiceRasterSnapshot()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                Service("svc-a"),
                Service("svc-b"),
            ],
            Resources =
            [
                Resource("res-a", "bind-a"),
                Resource("res-b", "bind-b"),
            ],
            StorageBindings =
            [
                Binding("bind-a", "res-a", 10),
                Binding("bind-b", "res-b", 11),
            ],
            Publications =
            [
                Publication("pub-a", "a", layerIndex: 0),
                Publication("pub-b", "b", layerIndex: 0),
            ],
        };
        return new MetadataV2GraphSnapshot(graph, "\"cog-two-svc\"", DateTimeOffset.UtcNow);
    }

    private static MetadataV2GraphSnapshot BuildSingleServiceSnapshot(int layerIndex, int storageLayerId)
    {
        var graph = new MetadataV2Graph
        {
            Services = [Service("svc-single")],
            Resources = [Resource("res-single", "bind-single")],
            StorageBindings = [Binding("bind-single", "res-single", storageLayerId)],
            Publications = [Publication("pub-single", "single", layerIndex)],
        };
        return new MetadataV2GraphSnapshot(graph, "\"cog-single\"", DateTimeOffset.UtcNow);
    }

    private static MetadataV2Service Service(string id) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        Protocols = [ServiceProtocols.ImageServer],
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2Object Resource(string id, string bindingId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        Type = MetadataV2ObjectType.RasterDataset,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        StorageBindingIds = [bindingId],
        PrimaryStorageBindingId = bindingId,
    };

    private static MetadataV2StorageBinding Binding(string id, string datasetId, int storageLayerId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        ObjectId = datasetId,
        StorageType = MetadataV2StorageType.RelationalTable,
        Locator = id,
        StorageLayerId = storageLayerId,
    };

    private static MetadataV2Layer Publication(string id, string suffix, int layerIndex) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        ServiceId = $"svc-{suffix}",
        ObjectId = $"res-{suffix}",
        StorageBindingId = $"bind-{suffix}",
        LayerTypeValue = MetadataV2LayerType.EsriImageLayer,
        IsPrimary = true,
        LayerIndex = layerIndex,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Admin;

public sealed class AdminLayerConfigurationTargetTests
{
    private const int StorageLayerId = 42;

    [UnitTest]
    public void Resolve_TwoRoutableFeatureResources_IsAmbiguousAndNamesBothServices()
    {
        var snapshot = Graph(
            Layer("res-a", "svc-a", "parcels", layerIndex: 0),
            Layer("res-b", "svc-b", "twin-service-6111", layerIndex: 0));

        var target = AdminLayerConfigurationTargets.Resolve(snapshot, StorageLayerId);

        target.IsAmbiguous.Should().BeTrue();
        target.Resource.Should().BeNull();
        target.ConflictDetail.Should().Contain("parcels").And.Contain("twin-service-6111");
    }

    [UnitTest]
    public async Task Write_AmbiguousStorageLayerId_DoesNotSave()
    {
        var store = new RecordingGraphStore(Graph(
            Layer("res-a", "svc-a", "parcels", layerIndex: 0),
            Layer("res-b", "svc-b", "roads", layerIndex: 0)));

        var target = await AdminLayerConfigurationTargets.WriteAsync(
            store,
            StorageLayerId,
            resource => resource with { PermanentFilter = new MetadataV2PermanentFilter { Expression = "1=1" } },
            CancellationToken.None);

        target.IsAmbiguous.Should().BeTrue();
        store.SaveCount.Should().Be(0);
    }

    [UnitTest]
    public async Task Write_RetiredTwinAndRasterSidecar_UpdatesOnlyTheRoutableFeature()
    {
        var store = new RecordingGraphStore(Graph(
            Layer("res-feature", "svc-a", "parcels", layerIndex: 0),
            Layer("res-twin", "svc-b", "twin", layerIndex: 0, retired: true),
            Layer("res-raster", "svc-image", "image", layerIndex: 0, type: MetadataV2ObjectType.RasterDataset)));

        var target = await AdminLayerConfigurationTargets.WriteAsync(
            store,
            StorageLayerId,
            resource => resource with
            {
                PermanentFilter = new MetadataV2PermanentFilter { Expression = "category = 'test'", Language = "arcgis-sql" }
            },
            CancellationToken.None);

        target.IsAmbiguous.Should().BeFalse();
        target.Resource!.Metadata.Id.Should().Be("res-feature");
        store.SaveCount.Should().Be(1);
        var saved = store.LastSaved!.Resources.ToDictionary(resource => resource.Metadata.Id, StringComparer.Ordinal);
        saved["res-feature"].PermanentFilter!.Expression.Should().Be("category = 'test'");
        saved["res-twin"].PermanentFilter.Should().BeNull();
        saved["res-raster"].PermanentFilter.Should().BeNull();
    }

    [UnitTest]
    public void ResolveServedOrNot_ServedAndRetiredResources_IsAmbiguous()
    {
        var snapshot = Graph(
            Layer("res-served", "svc-a", "parcels", layerIndex: 0),
            Layer("res-retired", "svc-b", "twin", layerIndex: 0, retired: true));

        var target = AdminLayerConfigurationTargets.ResolveServedOrNot(snapshot, StorageLayerId);

        target.IsAmbiguous.Should().BeTrue();
        target.Resource.Should().BeNull();
    }

    [UnitTest]
    public void Resolve_LegacyPublicationWithoutIdentifier_MatchesStorageLayerId()
    {
        var snapshot = Graph(Layer("res-legacy", "svc-a", "parcels", layerIndex: 4, legacyIdentifier: true));

        var target = AdminLayerConfigurationTargets.Resolve(snapshot, StorageLayerId);

        target.IsAmbiguous.Should().BeFalse();
        target.Resource!.Metadata.Id.Should().Be("res-legacy");
        snapshot.Graph.Publications.Single().Identifier.Should().BeNull();
        JsonSerializer.Serialize(snapshot.Graph.Publications.Single(), MetadataV2JsonContext.Default.MetadataV2Layer)
            .Should().Contain("\"identifier\":null").And.Contain("\"layerIndex\":4");
    }

    private static MetadataV2GraphSnapshot Graph(params MetadataV2Graph[] parts)
    {
        return new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Resources = parts.SelectMany(part => part.Resources).ToArray(),
                StorageBindings = parts.SelectMany(part => part.StorageBindings).ToArray(),
                Services = parts.SelectMany(part => part.Services).ToArray(),
                Publications = parts.SelectMany(part => part.Publications).ToArray(),
            },
            "etag-1",
            DateTimeOffset.UnixEpoch);
    }

    private static MetadataV2Graph Layer(
        string resourceId,
        string serviceId,
        string serviceName,
        int layerIndex,
        bool retired = false,
        bool legacyIdentifier = false,
        MetadataV2ObjectType type = MetadataV2ObjectType.FeatureDataset)
    {
        var bindingId = "binding-" + resourceId;
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(resourceId, resourceId, type,
                fields: [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }])
            .AddStorageBinding(bindingId, resourceId, resourceId, storageLayerId: StorageLayerId)
            .AddService(serviceId, serviceName)
            .AddPublication("pub-" + resourceId, serviceId, resourceId,
                layerIndex: layerIndex, storageBindingId: bindingId)
            .Build();
        return graph with
        {
            Resources = graph.Resources.Select(resource => retired
                ? resource with { Status = resource.Status with { Lifecycle = MetadataV2LifecycleStatus.Retired } }
                : resource).ToArray(),
            Publications = graph.Publications.Select(publication => legacyIdentifier
                ? publication with { Identifier = null!, LayerIndex = layerIndex }
                : publication).ToArray(),
        };
    }

    private sealed class RecordingGraphStore(MetadataV2GraphSnapshot initial) : IMetadataV2GraphStore
    {
        private MetadataV2GraphSnapshot _current = initial;

        public int SaveCount { get; private set; }

        public MetadataV2Graph? LastSaved { get; private set; }

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_current);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
        {
            SaveCount++;
            LastSaved = graph;
            _current = new MetadataV2GraphSnapshot(graph, "etag-2", DateTimeOffset.UnixEpoch);
            return Task.FromResult(_current);
        }

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision,
            string? expectedCurrentEtag,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}

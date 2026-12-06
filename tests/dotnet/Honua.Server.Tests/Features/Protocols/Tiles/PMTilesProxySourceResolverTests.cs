// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.Tiles;

public sealed class PMTilesProxySourceResolverTests
{
    [UnitTest]
    public async Task Resolve_StampedPublication_ReturnsThatSource()
    {
        var snapshot = await SnapshotAsync(SampleGraph());

        var source = PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
            ["serviceId"] = "svc-parcels",
            ["publicationId"] = "pub-parcels",
            ["resourceId"] = "res-parcels",
        });

        source.Should().NotBeNull();
        source!.Service.Metadata.Id.Should().Be("svc-parcels");
        source.Publication.Metadata.Id.Should().Be("pub-parcels");
        source.Resource.Metadata.Id.Should().Be("res-parcels");
    }

    [UnitTest]
    public async Task Resolve_LowercasedProviderKeys_StillBindsTheSource()
    {
        var snapshot = await SnapshotAsync(SampleGraph());
        var stamped = PMTilesProxySourceResolver.StampPublishMetadata(
            ImmutableDictionary<string, string>.Empty.Add("layerId", "0"),
            PMTilesProxySourceResolver.ResolveForPublish(snapshot, "parcels", 0));
        var lowered = stamped.ToDictionary(pair => pair.Key.ToLowerInvariant(), pair => pair.Value);

        var source = PMTilesProxySourceResolver.Resolve(snapshot, lowered);

        source.Should().NotBeNull();
        source!.Publication.Metadata.Id.Should().Be("pub-parcels");
    }

    [UnitTest]
    public async Task Resolve_RetiredPublication_ReturnsNull()
    {
        var graph = SampleGraph();
        var retired = graph with
        {
            Publications = graph.Publications.Select(publication => publication with
            {
                Status = publication.Status with { Lifecycle = MetadataV2LifecycleStatus.Retired }
            }).ToArray()
        };
        var snapshot = await SnapshotAsync(retired);

        PMTilesProxySourceResolver.Resolve(snapshot, StampedMetadata()).Should().BeNull();
    }

    [UnitTest]
    public async Task Resolve_ReboundResource_ReturnsNull()
    {
        var snapshot = await SnapshotAsync(SampleGraph());
        var metadata = StampedMetadata();
        metadata["resourceId"] = "res-other";

        PMTilesProxySourceResolver.Resolve(snapshot, metadata).Should().BeNull();
    }

    [UnitTest]
    public async Task Resolve_DuplicateMetadataKey_ReturnsNull()
    {
        var snapshot = await SnapshotAsync(SampleGraph());

        PMTilesProxySourceResolver.Resolve(snapshot, new[]
        {
            new KeyValuePair<string, string>("layerId", "0"),
            new KeyValuePair<string, string>("LAYERID", "0"),
            new KeyValuePair<string, string>("publicationId", "pub-parcels"),
        }).Should().BeNull();
    }

    [UnitTest]
    public async Task Resolve_LegacyLayerIdOnly_StillBindsARoutableSource()
    {
        var snapshot = await SnapshotAsync(SampleGraph());

        var source = PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
        });

        source.Should().NotBeNull();
        source!.Resource.Metadata.Id.Should().Be("res-parcels");
    }

    [UnitTest]
    public async Task Resolve_LegacyLayerId_TwoServices_ReturnsNull()
    {
        var snapshot = await SnapshotAsync(SharedLayerGraph());

        PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
        }).Should().BeNull();
    }

    [UnitTest]
    public async Task Resolve_LegacyServiceId_BindsThatServiceWhenAnotherServicePublishesTheLayer()
    {
        var snapshot = await SnapshotAsync(SharedLayerGraph());

        var source = PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
            ["serviceId"] = "svc-parcels",
        });

        source.Should().NotBeNull();
        source!.Service.Metadata.Id.Should().Be("svc-parcels");
        source.Resource.Metadata.Id.Should().Be("res-parcels");
    }

    [UnitTest]
    public async Task Resolve_LegacyUnknownService_ReturnsNull()
    {
        var snapshot = await SnapshotAsync(SampleGraph());

        PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
            ["serviceId"] = "svc-missing",
        }).Should().BeNull();
    }

    [UnitTest]
    public async Task Resolve_LegacySameServiceTwoPublications_BindsThatService()
    {
        var snapshot = await SnapshotAsync(new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "parcels")
            .AddStorageBinding("binding-parcels", "res-parcels", "features", storageLayerId: 0)
            .AddService("svc-parcels", "parcels")
            .AddPublication("pub-feature", "svc-parcels", "res-parcels", layerIndex: 0, storageBindingId: "binding-parcels")
            .AddPublication("pub-map", "svc-parcels", "res-parcels", layerIndex: 1, storageBindingId: "binding-parcels")
            .Build());

        var source = PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
        });

        source.Should().NotBeNull();
        source!.Service.Metadata.Id.Should().Be("svc-parcels");
    }

    [UnitTest]
    public async Task Resolve_LegacyLayerIndex_BindsWhenItIsTheOnlySource()
    {
        var snapshot = await SnapshotAsync(new TestMetadataV2GraphBuilder()
            .AddResource("res-other", "other")
            .AddStorageBinding("binding-other", "res-other", "features", storageLayerId: 7)
            .AddService("svc-public", "public-parcels")
            .AddPublication("pub-public", "svc-public", "res-other", layerIndex: 0, storageBindingId: "binding-other")
            .Build());

        var source = PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
        });

        source.Should().NotBeNull();
        source!.Service.Metadata.Id.Should().Be("svc-public");
        source.Resource.Metadata.Id.Should().Be("res-other");
    }

    [UnitTest]
    public async Task Resolve_LegacyIndexAndStorageDisagree_ReturnsNull()
    {
        var snapshot = await SnapshotAsync(new TestMetadataV2GraphBuilder()
            .AddResource("res-index", "indexed")
            .AddStorageBinding("binding-index", "res-index", "features", storageLayerId: 7)
            .AddResource("res-storage", "stored")
            .AddStorageBinding("binding-storage", "res-storage", "features", storageLayerId: 0)
            .AddService("svc-public", "public-parcels")
            .AddService("svc-private", "private-parcels")
            .AddPublication("pub-index", "svc-public", "res-index", layerIndex: 0, storageBindingId: "binding-index")
            .AddPublication("pub-storage", "svc-private", "res-storage", layerIndex: 5, storageBindingId: "binding-storage")
            .Build());

        PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
        }).Should().BeNull();
    }

    [UnitTest]
    public async Task Resolve_StampedBindingChanged_ReturnsNull()
    {
        var snapshot = await SnapshotAsync(SampleGraph());

        PMTilesProxySourceResolver.Resolve(snapshot, new Dictionary<string, string>
        {
            ["layerId"] = "0",
            ["serviceId"] = "svc-parcels",
            ["publicationId"] = "pub-parcels",
            ["resourceId"] = "res-parcels",
            ["storageBindingId"] = "binding-retired",
        }).Should().BeNull();
    }

    [UnitTest]
    public async Task ResolveForPublish_NamedService_BindsThatServicesLayer()
    {
        var snapshot = await SnapshotAsync(SampleGraph());

        var source = PMTilesProxySourceResolver.ResolveForPublish(snapshot, "parcels", 0);

        source.Should().NotBeNull();
        source!.Service.Metadata.Id.Should().Be("svc-parcels");
        source.Publication.Metadata.Id.Should().Be("pub-parcels");
    }

    [UnitTest]
    public async Task ResolveForPublish_NamedServiceWithoutThatIndex_DoesNotFallBackToAStorageLayerId()
    {
        var snapshot = await SnapshotAsync(CrossServiceGraph());

        PMTilesProxySourceResolver.ResolveForPublish(snapshot, "parcels", 7).Should().BeNull(
            "7 is a storage layer id, and the parcels service has no layer index 7");
        PMTilesProxySourceResolver.ResolveForPublish(snapshot, "roads", 7).Should().BeNull(
            "7 is the roads resource's storage layer id, not a roads layer index");
        PMTilesProxySourceResolver.ResolveForPublish(snapshot, "missing-service", 0).Should().BeNull();
    }

    [UnitTest]
    public async Task ResolveForPublish_NamedService_UsesOnlyThatServicesLayerIndex()
    {
        var snapshot = await SnapshotAsync(CrossServiceGraph());

        var roads = PMTilesProxySourceResolver.ResolveForPublish(snapshot, "roads", 0);

        roads.Should().NotBeNull();
        roads!.Publication.Metadata.Id.Should().Be("pub-roads");
    }

    [UnitTest]
    public async Task ResolveForPublish_NoService_MatchesOnlyTheStorageLayerId()
    {
        var snapshot = await SnapshotAsync(CrossServiceGraph());

        PMTilesProxySourceResolver.ResolveForPublish(snapshot, null, 7)!
            .Publication.Metadata.Id.Should().Be("pub-roads");
        PMTilesProxySourceResolver.ResolveForPublish(snapshot, null, 3).Should().BeNull(
            "3 is no storage layer id, only a parcels layer index");
    }

    [UnitTest]
    public async Task ResolveForPublish_PublicationWithoutIndex_IsAddressedByStorageIdUnlessAnIndexTakesIt()
    {
        var snapshot = await SnapshotAsync(new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "parcels")
            .AddStorageBinding("binding-parcels", "res-parcels", "features", storageLayerId: 0)
            .AddResource("res-roads", "roads")
            .AddStorageBinding("binding-roads", "res-roads", "features", storageLayerId: 5)
            .AddService("svc-mixed", "mixed")
            .AddPublication("pub-parcels", "svc-mixed", "res-parcels", layerIndex: 5)
            .AddPublication("pub-roads", "svc-mixed", "res-roads")
            .Build());

        PMTilesProxySourceResolver.ResolveForPublish(snapshot, "mixed", 5)!
            .Publication.Metadata.Id.Should().Be("pub-parcels", "an explicit layer index wins");
    }

    // Parcels: storage layer 0, published at index 3. Roads: storage layer 7, published at index 0.
    private static MetadataV2Graph CrossServiceGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "parcels")
            .AddStorageBinding("binding-parcels", "res-parcels", "features", storageLayerId: 0)
            .AddResource("res-roads", "roads")
            .AddStorageBinding("binding-roads", "res-roads", "features", storageLayerId: 7)
            .AddService("svc-parcels", "parcels")
            .AddService("svc-roads", "roads")
            .AddPublication("pub-parcels", "svc-parcels", "res-parcels", layerIndex: 3)
            .AddPublication("pub-roads", "svc-roads", "res-roads", layerIndex: 0)
            .Build();

    private static Dictionary<string, string> StampedMetadata() => new()
    {
        ["layerId"] = "0",
        ["serviceId"] = "svc-parcels",
        ["publicationId"] = "pub-parcels",
        ["resourceId"] = "res-parcels",
    };

    private static MetadataV2Graph SharedLayerGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "parcels")
            .AddStorageBinding("binding-parcels", "res-parcels", "features", storageLayerId: 0)
            .AddService("svc-parcels", "parcels")
            .AddService("svc-public", "public-parcels")
            .AddPublication("pub-parcels", "svc-parcels", "res-parcels", layerIndex: 0)
            .AddPublication("pub-public", "svc-public", "res-parcels", layerIndex: 0)
            .Build();

    private static MetadataV2Graph SampleGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "parcels")
            .AddStorageBinding("binding-parcels", "res-parcels", "features", storageLayerId: 0)
            .AddService("svc-parcels", "parcels")
            .AddPublication("pub-parcels", "svc-parcels", "res-parcels", layerIndex: 0)
            .Build();

    private static async Task<MetadataV2GraphSnapshot> SnapshotAsync(MetadataV2Graph graph)
        => await new TestMetadataV2GraphProvider(graph).GetCurrentAsync();
}

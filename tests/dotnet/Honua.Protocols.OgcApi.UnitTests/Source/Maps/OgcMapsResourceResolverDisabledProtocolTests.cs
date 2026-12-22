// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Api.Maps.Handlers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps;

[Protocol(TestProtocols.OgcApiMaps)]
public sealed class OgcMapsResourceResolverDisabledProtocolTests
{
    [UnitTest]
    public void ResolveOgcApiMapsService_LayerWithDisabledProtocol_ReturnsNullWhileSiblingRemainsEnabled()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-disabled", "roads", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-disabled", "res-disabled", "roads", storageLayerId: 1)
            .AddResource("res-enabled", "parcels", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-enabled", "res-enabled", "parcels", storageLayerId: 2)
            .AddService("svc", "catalog", protocols: [ServiceProtocols.OgcApiMaps, ServiceProtocols.OgcApiTiles])
            .AddPublication("pub-disabled", "svc", "res-disabled", layerIndex: 0)
            .AddPublication("pub-enabled", "svc", "res-enabled", layerIndex: 1)
            .Build();

        var updatedPublications = graph.Publications
            .Select(pub => pub.Metadata.Id == "pub-disabled"
                ? pub with { DisabledProtocols = [ServiceProtocols.OgcApiMaps] }
                : pub)
            .ToArray();
        var snapshot = new MetadataV2GraphSnapshot(graph with { Publications = updatedPublications }, "etag-1", DateTimeOffset.UtcNow);

        var disabledResource = snapshot.Index.ResourcesById["res-disabled"];
        var enabledResource = snapshot.Index.ResourcesById["res-enabled"];

        OgcMapsResourceResolver.ResolveOgcApiMapsService(snapshot, disabledResource).Should().BeNull();
        OgcMapsResourceResolver.ResolveOgcApiMapsService(snapshot, enabledResource).Should().NotBeNull();
        OgcMapsResourceResolver.IsProtocolEnabled(
            snapshot.Index.ServicesById["svc"],
            snapshot.Index.PublicationsById["pub-disabled"],
            ServiceProtocols.OgcApiTiles).Should().BeTrue();
    }
}

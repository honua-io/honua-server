// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Tests.Features.Metadata;

[Trait("Tier", "Fast")]
public sealed class LayersServedThroughTests
{
    private static readonly MetadataV2Service Service = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "service", Name = "service" }
    };

    [Theory]
    [InlineData(ServiceProtocols.MapServer, "map")]
    [InlineData(ServiceProtocols.FeatureServer, "feature")]
    [InlineData(ServiceProtocols.Stac, "stac")]
    [InlineData(ServiceProtocols.Grpc, "feature")]
    public void LayersServedThrough_LayerPublishedAsSeveralTypes_ReturnsOnePublicationPreferringTheProtocolsOwn(
        string protocol, string expectedId)
        => ServedIds(protocol,
            Layer("stac", MetadataV2LayerType.StacCollection),
            Layer("map", MetadataV2LayerType.EsriMapLayer),
            Layer("feature", MetadataV2LayerType.EsriFeatureLayer)).Should().Equal(expectedId);

    [Fact]
    public void LayersServedThrough_LayerPublishedOnlyAsAnotherType_IsStillServed()
        => ServedIds(ServiceProtocols.MapServer, Layer("stac", MetadataV2LayerType.StacCollection)).Should().Equal("stac");

    [Fact]
    public void LayersServedThrough_PreferredPublicationHiddenOrWithdrawn_ServesTheRemainingOne()
    {
        var otherTenant = Layer("map", MetadataV2LayerType.EsriMapLayer);
        otherTenant = otherTenant with { Metadata = otherTenant.Metadata with { Tenant = "another-tenant" } };
        var withdrawn = Layer("feature", MetadataV2LayerType.EsriFeatureLayer) with { DisabledProtocols = [ServiceProtocols.MapServer] };

        ServedIds(ServiceProtocols.MapServer, otherTenant, withdrawn, Layer("stac", MetadataV2LayerType.StacCollection))
            .Should().Equal("stac");
    }

    [Fact]
    public void LayersServedThrough_SeveralLayers_KeepsTheirPublishedOrder()
        => ServedIds(ServiceProtocols.MapServer,
            Layer("b-stac", MetadataV2LayerType.StacCollection, layerIndex: 1),
            Layer("a", MetadataV2LayerType.EsriFeatureLayer),
            Layer("b", MetadataV2LayerType.EsriFeatureLayer, layerIndex: 1)).Should().Equal("b", "a");

    private static IEnumerable<string> ServedIds(string protocol, params MetadataV2Layer[] publications)
    {
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Revision = 1,
            Services = [Service],
            Resources = [new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "dataset", Name = "dataset" } }],
            Publications = publications
        }, "layers-served-through", DateTimeOffset.UnixEpoch);
        return snapshot.LayersServedThrough(Service, protocol, tenantId: null).Select(static layer => layer.Metadata.Id);
    }

    private static MetadataV2Layer Layer(string id, MetadataV2LayerType type, int layerIndex = 0) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        PublicationType = type,
        ServiceId = Service.Metadata.Id,
        ResourceId = "dataset",
        LayerIndex = layerIndex
    };
}

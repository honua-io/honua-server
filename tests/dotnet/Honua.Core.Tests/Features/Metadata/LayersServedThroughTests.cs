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
            Layer("stac", ServiceProtocols.Stac),
            Layer("map", ServiceProtocols.MapServer),
            Layer("feature", ServiceProtocols.FeatureServer)).Should().Equal(expectedId);

    [Fact]
    public void LayersServedThrough_LayerPublishedOnlyAsAnotherType_IsStillServed()
        => ServedIds(ServiceProtocols.MapServer, Layer("stac", ServiceProtocols.Stac)).Should().Equal("stac");

    [Fact]
    public void LayersServedThrough_PreferredPublicationHiddenOrWithdrawn_ServesTheRemainingOne()
    {
        var otherTenant = Layer("map", ServiceProtocols.MapServer);
        otherTenant = otherTenant with { Metadata = otherTenant.Metadata with { Tenant = "another-tenant" } };
        var withdrawn = Layer("feature", ServiceProtocols.FeatureServer) with { DisabledProtocols = [ServiceProtocols.MapServer] };

        ServedIds(ServiceProtocols.MapServer, otherTenant, withdrawn, Layer("stac", ServiceProtocols.Stac))
            .Should().Equal("stac");
    }

    [Fact]
    public void LayersServedThrough_SeveralLayers_KeepsTheirPublishedOrder()
        => ServedIds(ServiceProtocols.MapServer,
            Layer("b-stac", ServiceProtocols.Stac, layerIndex: 1),
            Layer("a", ServiceProtocols.FeatureServer),
            Layer("b", ServiceProtocols.FeatureServer, layerIndex: 1)).Should().Equal("b", "a");

    [Fact]
    public void LayersServedThrough_AnotherPublicationOfTheLayerIsPrimary_IsPrimary()
        => ServedBesidePrimaryOgcEntryOf("dataset").IsPrimary.Should().BeTrue();

    [Fact]
    public void LayersServedThrough_LayerOfAnotherDatasetWithTheSameNumberIsPrimary_IsNotPrimary()
        => ServedBesidePrimaryOgcEntryOf("another-dataset").IsPrimary.Should().BeFalse();

    private static MetadataV2Layer ServedBesidePrimaryOgcEntryOf(string dataset)
    {
        var primary = Layer("ogc", ServiceProtocols.OgcFeatures) with { IsPrimary = true, ResourceId = dataset };
        var served = Served(ServiceProtocols.Grpc, Layer("feature", ServiceProtocols.FeatureServer), primary).Single();
        served.Metadata.Id.Should().Be("feature");
        return served;
    }

    private static IEnumerable<string> ServedIds(string protocol, params MetadataV2Layer[] publications)
        => Served(protocol, publications).Select(static layer => layer.Metadata.Id);

    private static IEnumerable<MetadataV2Layer> Served(string protocol, params MetadataV2Layer[] publications)
    {
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Revision = 1,
            Services = [Service],
            Resources = [Dataset("dataset"), Dataset("another-dataset")],
            Publications = publications
        }, "layers-served-through", DateTimeOffset.UnixEpoch);
        return snapshot.LayersServedThrough(Service, (protocol, null));
    }

    private static MetadataV2Object Dataset(string id) => new() { Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id } };

    private static MetadataV2Layer Layer(string id, string publishedFor, int layerIndex = 0) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        PublicationType = Enum.GetValues<MetadataV2LayerType>().Single(type => ServiceProtocols.IsPreferredPublicationType(publishedFor, type)),
        ServiceId = Service.Metadata.Id,
        ResourceId = "dataset",
        LayerIndex = layerIndex
    };
}

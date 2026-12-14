// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using NSubstitute;

namespace Honua.Server.Tests.Features.Styling;

// A write addressed by storage layer id reaches that layer, whatever its name shares with other layers or catalog styles.
[Trait("Component", "Styling")]
public sealed class OgcStyleProjectionLayerWriteTests
{
    private const string SharedName = "parcels";
    private const int FirstLayerId = 501;
    private const int SecondLayerId = 502;
    private const string Style = """{"version":8,"sources":{"s":{"type":"vector"}},"layers":[{"id":"p","type":"fill","source":"s","source-layer":"parcels"}]}""";

    private readonly ILayerStyleService _styles = Substitute.For<ILayerStyleService>();
    private readonly ILayerStyleCatalog _layerStyles = Substitute.For<ILayerStyleCatalog>();
    private readonly IStyleCatalog _catalog = Substitute.For<IStyleCatalog>();

    public OgcStyleProjectionLayerWriteTests()
    {
        _styles.UpdateMapLibreStyleIfVersionAsync(Arg.Any<MetadataV2Object>(), Arg.Any<ConditionalLayerStyle>(), Arg.Any<CancellationToken>())
            .Returns(new LayerStyleUpdateResult(LayerStyleUpdateStatus.Updated, null, null));
        _catalog.GetStyleAsync(SharedName, Arg.Any<CancellationToken>())
            .Returns(new StyleCatalogRecord { StyleId = SharedName, MapLibreStyleJson = "{}" });
    }

    [UnitTest]
    public async Task UpdateLayerStyle_NameSharedWithAnotherLayerAndACatalogStyle_WritesOnlyTheAddressedLayer()
    {
        var result = await Projection().UpdateLayerStyleAsync(
            new OgcLayerStyleWrite(SecondLayerId, Style, new OgcStyleWriteOptions { ExpectedVersion = 3 }));

        result.Status.Should().Be(OgcStyleUpdateStatus.Updated);
        result.StorageLayerId.Should().Be(SecondLayerId);
        await _styles.Received(1).UpdateMapLibreStyleIfVersionAsync(
            Arg.Is<MetadataV2Object>(resource => resource.Metadata.Id == "resource-second"),
            Arg.Is<ConditionalLayerStyle>(write => write.LayerId == SecondLayerId && write.ExpectedVersion == 3),
            Arg.Any<CancellationToken>());
        await _catalog.DidNotReceiveWithAnyArgs().UpdateStyleAsync(default!, default!);
    }

    [UnitTest]
    public async Task ListStyles_SameNamedLayersInTwoServices_EachHasItsOwnStyleId()
    {
        var styles = await Projection().ListStylesAsync();

        styles.Select(style => style.StyleId).Should().Contain(["resource-first", "resource-second"])
            .And.NotContain(SharedName);
    }

    [UnitTest]
    public async Task UpdateStyle_SameNamedLayersInTwoServices_WritesOnlyTheLayerTheStyleIdNames()
    {
        var result = await Projection().UpdateStyleAsync(
            "resource-second", Style, new OgcStyleWriteOptions { ExpectedVersion = 3 });

        result.Status.Should().Be(OgcStyleUpdateStatus.Updated);
        result.StorageLayerId.Should().Be(SecondLayerId);
        await _styles.Received(1).UpdateMapLibreStyleIfVersionAsync(
            Arg.Is<MetadataV2Object>(resource => resource.Metadata.Id == "resource-second"),
            Arg.Is<ConditionalLayerStyle>(write => write.LayerId == SecondLayerId),
            Arg.Any<CancellationToken>());
        await _styles.DidNotReceive().UpdateMapLibreStyleIfVersionAsync(
            Arg.Any<MetadataV2Object>(),
            Arg.Is<ConditionalLayerStyle>(write => write.LayerId == FirstLayerId),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task UpdateLayerStyle_LayerNoLongerInTheCatalog_IsNotFound()
    {
        var result = await Projection().UpdateLayerStyleAsync(new OgcLayerStyleWrite(999, Style, new OgcStyleWriteOptions()));

        result.Status.Should().Be(OgcStyleUpdateStatus.NotFound);
        await _styles.DidNotReceiveWithAnyArgs().UpdateMapLibreStyleIfVersionAsync(default!, default!, default);
    }

    [UnitTest]
    public async Task GetLayerStyleRevision_ReturnsTheLayerRowVersionAndStoredDocument()
    {
        _layerStyles.GetLayerStyleWriteVersionAsync(SecondLayerId, Arg.Any<CancellationToken>()).Returns(4);
        _layerStyles.GetLayerStyleAsync(SecondLayerId, Arg.Any<CancellationToken>())
            .Returns(new LayerStyleDefinition { LayerId = SecondLayerId, MapLibreStyleJson = Style });

        var revision = await Projection().GetLayerStyleRevisionAsync(SecondLayerId);

        revision.Should().Be(new OgcLayerStyleRevision(4, Style));
    }

    private OgcStyleProjection Projection()
    {
        var spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Polygon };
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("resource-first", SharedName, spatial: spatial)
            .AddStorageBinding("binding-first", "resource-first", "public.parcels_a", storageLayerId: FirstLayerId)
            .AddResource("resource-second", SharedName, spatial: spatial)
            .AddStorageBinding("binding-second", "resource-second", "public.parcels_b", storageLayerId: SecondLayerId)
            .BuildProvider();
        return new OgcStyleProjection(graph, _styles, _layerStyles, new GeoServicesStyleConverter(), _catalog);
    }
}

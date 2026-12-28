// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wms;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Protocols.OgcClassic.UnitTests.Source.Wms;

public sealed class WmsCapabilitiesLegendHardeningTests
{
    private const string CategorizedStyleJson = """
        {
          "version": 8,
          "layers": [
            {
              "id": "classified-fill",
              "type": "fill",
              "paint": {
                "fill-color": [
                  "match",
                  ["get", "secret_tier"],
                  "TOP-SECRET-CLASSIFICATION-ALPHA", "#ff0000",
                  "TOP-SECRET-CLASSIFICATION-BETA", "#00ff00",
                  "TOP-SECRET-CLASSIFICATION-GAMMA", "#0000ff",
                  "TOP-SECRET-CLASSIFICATION-DELTA", "#ffff00",
                  "#cccccc"
                ]
              }
            }
          ]
        }
        """;

    [UnitTest]
    public async Task ResolveLegendDimensionForCapabilitiesAsync_MaskedStyleField_ExcludesWithheldClasses()
    {
        var styleCatalog = Substitute.For<ILayerStyleCatalog>();
        styleCatalog.GetLayerStyleAsync(7, Arg.Any<CancellationToken>())
            .Returns(new LayerStyleDefinition { LayerId = 7, MapLibreStyleJson = CategorizedStyleJson });

        var resource = CreateVectorResource();
        var descriptor = new WmsRequestHandlers.LegendLayerDescriptor(resource, 7, "parcels");

        await using var unmaskedServices = new ServiceCollection()
            .AddSingleton(styleCatalog)
            .BuildServiceProvider();
        var unmasked = await WmsRequestHandlers.ResolveLegendDimensionForCapabilitiesAsync(
            new DefaultHttpContext { RequestServices = unmaskedServices },
            descriptor,
            CancellationToken.None);

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(resource, Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_tier"));
        await using var maskedServices = new ServiceCollection()
            .AddSingleton(styleCatalog)
            .AddSingleton(masks)
            .BuildServiceProvider();
        var masked = await WmsRequestHandlers.ResolveLegendDimensionForCapabilitiesAsync(
            new DefaultHttpContext { RequestServices = maskedServices },
            descriptor,
            CancellationToken.None);

        Assert.NotNull(unmasked);
        Assert.NotNull(masked);
        Assert.True(masked.Value.Height < unmasked.Value.Height,
            "withheld classification field must not inflate capabilities legend height");
    }

    [UnitTest]
    public async Task ResolveLegendDimensionForCapabilitiesAsync_StyleCatalogFailure_MarksDegradedAndReturnsNull()
    {
        var styleCatalog = Substitute.For<ILayerStyleCatalog>();
        styleCatalog.GetLayerStyleAsync(7, Arg.Any<CancellationToken>())
            .Returns<LayerStyleDefinition?>(_ => throw new IOException("transient style catalog timeout"));
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(styleCatalog)
            .BuildServiceProvider();
        var descriptor = new WmsRequestHandlers.LegendLayerDescriptor(CreateVectorResource(), 7, "parcels");

        using var degradation = CapabilitiesBuildDegradation.Begin();
        var dimension = await WmsRequestHandlers.ResolveLegendDimensionForCapabilitiesAsync(
            new DefaultHttpContext { RequestServices = services },
            descriptor,
            CancellationToken.None);

        Assert.Null(dimension);
        Assert.True(degradation.IsDegraded);
    }

    private static MetadataV2Object CreateVectorResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" },
        Type = MetadataV2ObjectType.FeatureDataset,
        Spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Polygon,
            PrimaryGeometryField = "geometry"
        },
        SchemaFields =
        [
            new MetadataV2Field { Name = "secret_tier", Type = MetadataV2FieldType.String }
        ]
    };
}

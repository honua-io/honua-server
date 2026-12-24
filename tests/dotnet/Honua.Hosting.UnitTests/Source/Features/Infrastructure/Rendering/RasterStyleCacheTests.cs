// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public sealed class RasterStyleCacheTests
{
    private const string CircleStyle =
        """[{"id":"trees","type":"circle","paint":{"circle-radius":7}}]""";

    [UnitTest]
    public void Store_LayerChurn_KeepsOnlyTheMostRecentAdmissions()
    {
        var cache = new RasterMapRenderingPipeline.RasterStyleCache<string>(static text => text.Length);
        const int limit = RasterMapRenderingPipeline.RasterStyleCache<string>.MaxEntries;

        for (var id = 0; id < 3 * limit; id++)
        {
            cache.Store(id, string.Empty);
        }

        for (var id = 0; id < 2 * limit; id++)
        {
            cache.Find(id).Should().BeNull();
        }

        cache.Find(2 * limit).Should().BeEmpty();
        cache.Find(3 * limit - 1).Should().BeEmpty();
    }

    [UnitTest]
    public void Store_ReplacingStyles_ReclaimsTextBudgetAndCountsEachLayerOnce()
    {
        const int limit = RasterMapRenderingPipeline.RasterStyleCache<string>.MaxTextCharacters;
        var cache = new RasterMapRenderingPipeline.RasterStyleCache<string>(static text => text.Length * (long)(limit / 4));

        cache.Store(1, "abc");
        cache.Store(1, "a");
        cache.Store(2, "xyz");
        cache.Find(1).Should().Be("a");
        cache.Store(3, "b");

        cache.Find(1).Should().BeNull();
        cache.Find(2).Should().Be("xyz");
        cache.Find(3).Should().Be("b");
        cache.Store(4, "oversized");
        cache.Find(4).Should().BeNull();
        cache.Find(2).Should().Be("xyz");
        cache.Store(2, "oversized");
        cache.Find(2).Should().BeNull();
        cache.Store(2, "xyz");
        cache.Find(3).Should().Be("b");
        cache.Store(4, "a");
        cache.Find(3).Should().BeNull();
        cache.Find(2).Should().Be("xyz");
    }

    [UnitTest]
    public void GetRasterStylePlan_SameLayer_ReusesOnlyMatchingVersionAndDocument()
    {
        var style = new LayerStyleDefinition { LayerId = 79221, MapLibreStyleJson = CircleStyle };
        var first = RasterMapRenderingPipeline.GetRasterStylePlan(style, style.LayerId);
        RasterMapRenderingPipeline.GetRasterStylePlan(style, style.LayerId).Should().BeSameAs(first);

        var revised = style with { StyleVersion = 1 };
        RasterMapRenderingPipeline.GetRasterStylePlan(revised, style.LayerId).Should().NotBeSameAs(first);
        var removed = revised with { MapLibreStyleJson = null };
        RasterMapRenderingPipeline.GetRasterStylePlan(removed, style.LayerId).StyleLayers.Should().BeEmpty();
    }

    [UnitTest]
    public void GetRasterStylePlan_ConcurrentReplacements_AlwaysUsesTheRequestedDocument()
    {
        var circle = new LayerStyleDefinition { LayerId = 79223, MapLibreStyleJson = CircleStyle };
        var empty = circle with { MapLibreStyleJson = null };

        Parallel.For(0, 128, iteration =>
        {
            var style = iteration % 2 == 0 ? circle : empty;
            var plan = RasterMapRenderingPipeline.GetRasterStylePlan(style, style.LayerId);
            plan.MapLibreStyleJson.Should().Be(style.MapLibreStyleJson);
        });
    }

    [UnitTest]
    public void ResolveSavedStylePlan_FailedConversion_RetriesOnlyAfterTheDocumentChanges()
    {
        var converter = Substitute.For<IGeoServicesStyleConverter>();
        var attempts = 0;
        converter.Convert(default, default, string.Empty, default).ReturnsForAnyArgs(_ => ++attempts == 1
            ? throw new InvalidOperationException()
            : new GeoServicesStyleConversionResult(CircleStyle, []));
        var invalid = SavedLayer("""{"renderer":"unsupported"}""");
        var valid = SavedLayer("""{"renderer":"circle"}""");

        RasterMapRenderingPipeline.ResolveSavedStylePlan(invalid, 79222, converter).Should().BeNull();
        RasterMapRenderingPipeline.ResolveSavedStylePlan(invalid, 79222, converter).Should().BeNull();
        var plan = RasterMapRenderingPipeline.ResolveSavedStylePlan(valid, 79222, converter);

        plan!.SimpleCircleStyle!.Radius.Should().Be(7);
        RasterMapRenderingPipeline.ResolveSavedStylePlan(valid, 79222, converter).Should().BeSameAs(plan);
        attempts.Should().Be(2);
    }

    private static MetadataV2Object SavedLayer(string json)
    {
        using var document = JsonDocument.Parse(json);
        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "trees", Name = "trees" },
            Extensions = new Dictionary<string, JsonElement> { ["geoservices:drawingInfo"] = document.RootElement.Clone() }
        };
    }
}

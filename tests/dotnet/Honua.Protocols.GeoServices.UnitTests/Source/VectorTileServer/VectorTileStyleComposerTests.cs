// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.VectorTileServer.Services;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VectorTileServer;

public sealed class VectorTileStyleComposerTests
{
    private const string ServiceName = "test";
    private const string SourceId = "service";
    private const string TileUrl = "https://host/rest/services/test/VectorTileServer/tile/{z}/{y}/{x}.pbf";
    private const string SpriteUrl = "https://host/rest/services/test/VectorTileServer/resources/sprites/sprite";
    private const string GlyphsUrl = "https://host/rest/services/test/VectorTileServer/resources/fonts/{fontstack}/{range}.pbf";
    private const string ServiceUrl = "https://host/rest/services/test/VectorTileServer";

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void Compose_DefaultPointStyle_OmitsSpriteAndGlyphs()
    {
        var json = ComposeWithSpriteAndGlyphs(null, MetadataV2GeometryType.Point);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        root.GetProperty("version").GetInt32().Should().Be(8);
        root.TryGetProperty("sprite", out _).Should().BeFalse("the default point style has no symbol layers");
        root.TryGetProperty("glyphs", out _).Should().BeFalse("the default point style has no symbol layers");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void Compose_StoredStyleWithSymbolLayer_EmitsAbsoluteSpriteAndGlyphs()
    {
        const string storedStyle = """
            {
              "version": 8,
              "sources": {
                "service": { "type": "vector", "tiles": ["https://old/tiles/{z}/{y}/{x}.pbf"] }
              },
              "layers": [
                {
                  "id": "labels",
                  "type": "symbol",
                  "source": "service",
                  "source-layer": "layer",
                  "layout": { "text-field": "{name}", "text-font": ["Honua Default"] }
                }
              ]
            }
            """;

        var json = ComposeWithSpriteAndGlyphs(storedStyle, MetadataV2GeometryType.Point);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        root.GetProperty("sprite").GetString().Should().Be(SpriteUrl);
        root.GetProperty("glyphs").GetString().Should().Be(GlyphsUrl);

        // The vector source must still be rewritten onto this service's tile route.
        var tile = root.GetProperty("sources").GetProperty("service")
            .GetProperty("tiles")[0].GetString();
        tile.Should().Be(TileUrl);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void Compose_StoredStyleWithSymbolLayer_StripsStaleStoredSpriteAndGlyphs()
    {
        // A stored style may carry sprite/glyphs pointers that do not resolve on this server;
        // the composer must replace them with this service's absolute references, never echo
        // the stale ones.
        const string storedStyle = """
            {
              "version": 8,
              "sprite": "https://stale/sprite",
              "glyphs": "https://stale/fonts/{fontstack}/{range}.pbf",
              "sources": { "service": { "type": "vector", "url": "https://old/tilejson" } },
              "layers": [
                { "id": "labels", "type": "symbol", "source": "service", "source-layer": "layer" }
              ]
            }
            """;

        var json = ComposeWithSpriteAndGlyphs(storedStyle, MetadataV2GeometryType.Point);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        root.GetProperty("sprite").GetString().Should().Be(SpriteUrl);
        root.GetProperty("glyphs").GetString().Should().Be(GlyphsUrl);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void Compose_StoredStyleWithoutSymbolLayer_OmitsSpriteAndGlyphs()
    {
        const string storedStyle = """
            {
              "version": 8,
              "sources": { "service": { "type": "vector", "tiles": ["https://old/{z}/{y}/{x}.pbf"] } },
              "layers": [
                { "id": "fill", "type": "fill", "source": "service", "source-layer": "layer" }
              ]
            }
            """;

        var json = ComposeWithSpriteAndGlyphs(storedStyle, MetadataV2GeometryType.Polygon);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        root.TryGetProperty("sprite", out _).Should().BeFalse();
        root.TryGetProperty("glyphs", out _).Should().BeFalse();
    }

    [UnitTest]
    public void Issue5534_DefaultStyle_VectorSourceReferencesTheServiceDescriptor()
    {
        var json = VectorTileStyleComposer.Compose(new VectorTileStyleOptions
        {
            StoredMapLibreJson = null,
            ServiceName = ServiceName,
            SourceId = SourceId,
            TileUrl = TileUrl,
            GeometryType = MetadataV2GeometryType.Point,
            SpriteUrl = SpriteUrl,
            GlyphsUrl = GlyphsUrl,
            ServiceUrl = ServiceUrl
        });

        using var document = JsonDocument.Parse(json);
        var source = document.RootElement.GetProperty("sources").GetProperty(SourceId);

        source.GetProperty("type").GetString().Should().Be("vector");
        source.GetProperty("url").GetString().Should().Be(ServiceUrl);
        source.GetProperty("tiles").EnumerateArray().Select(tile => tile.GetString())
            .Should().Equal(TileUrl);
    }

    [UnitTest]
    public void Issue5534_StoredStyle_EveryVectorSourceUrlIsReplacedWithTheServiceDescriptor()
    {
        const string storedStyle = """
            {
              "version": 8,
              "sources": {
                "service": { "type": "vector", "url": "https://old/tilejson" },
                "other": { "type": "vector", "tiles": ["https://old/{z}/{y}/{x}.pbf"] }
              },
              "layers": [
                { "id": "fill", "type": "fill", "source": "service", "source-layer": "layer" }
              ]
            }
            """;

        var json = VectorTileStyleComposer.Compose(new VectorTileStyleOptions
        {
            StoredMapLibreJson = storedStyle,
            ServiceName = ServiceName,
            SourceId = SourceId,
            TileUrl = TileUrl,
            GeometryType = MetadataV2GeometryType.Polygon,
            SpriteUrl = SpriteUrl,
            GlyphsUrl = GlyphsUrl,
            ServiceUrl = ServiceUrl
        });

        using var document = JsonDocument.Parse(json);
        foreach (var source in document.RootElement.GetProperty("sources").EnumerateObject())
        {
            source.Value.GetProperty("url").GetString().Should().Be(ServiceUrl, source.Name);
            source.Value.GetProperty("tiles").EnumerateArray().Select(tile => tile.GetString())
                .Should().Equal(TileUrl);
        }
    }

    [UnitTest]
    public void Compose_WithoutServiceUrl_DropsStoredSourceUrl()
    {
        const string storedStyle = """
            {
              "version": 8,
              "sources": { "service": { "type": "vector", "url": "https://old/tilejson" } },
              "layers": [
                { "id": "fill", "type": "fill", "source": "service", "source-layer": "layer" }
              ]
            }
            """;

        var json = VectorTileStyleComposer.Compose(new VectorTileStyleOptions
        {
            StoredMapLibreJson = storedStyle,
            ServiceName = ServiceName,
            SourceId = SourceId,
            TileUrl = TileUrl,
            GeometryType = MetadataV2GeometryType.Polygon
        });

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("sources").GetProperty(SourceId)
            .TryGetProperty("url", out _).Should().BeFalse();
    }

    [UnitTest]
    public void Compose_DefaultStyle_UsesDefaultTileZoomLimit()
    {
        var json = VectorTileStyleComposer.Compose(new VectorTileStyleOptions
        {
            StoredMapLibreJson = null,
            ServiceName = ServiceName,
            SourceId = SourceId,
            TileUrl = TileUrl,
            GeometryType = MetadataV2GeometryType.Point
        });

        using var document = JsonDocument.Parse(json);
        var source = document.RootElement.GetProperty("sources").GetProperty(SourceId);
        source.GetProperty("maxzoom").GetInt32().Should().Be(new TileLimits().MaxTileZoom);
    }

    [UnitTest]
    public void Compose_ConfiguredLimits_NarrowsEveryOwnedSourceAndPreservesTighterRanges()
    {
        const string storedStyle = """
            {
              "version": 8,
              "sources": {
                "wide": { "type": "vector", "minzoom": 0, "maxzoom": 22 },
                "implicit": { "type": "vector" },
                "narrow": { "type": "vector", "minzoom": 5, "maxzoom": 10 }
              },
              "layers": []
            }
            """;
        var json = VectorTileStyleComposer.Compose(new VectorTileStyleOptions
        {
            StoredMapLibreJson = storedStyle,
            ServiceName = ServiceName,
            SourceId = SourceId,
            TileUrl = TileUrl,
            GeometryType = MetadataV2GeometryType.Point,
            TileLimits = new TileLimits { MinTileZoom = 3, MaxTileZoom = 12 }
        });

        using var document = JsonDocument.Parse(json);
        var sources = document.RootElement.GetProperty("sources");
        foreach (var source in sources.EnumerateObject())
        {
            var narrow = source.Name == "narrow";
            source.Value.GetProperty("minzoom").GetInt32().Should().Be(narrow ? 5 : 3);
            source.Value.GetProperty("maxzoom").GetInt32().Should().Be(narrow ? 10 : 12);
            source.Value.GetProperty("tiles")[0].GetString().Should().Be(TileUrl);
        }
        sources.EnumerateObject().Should().HaveCount(4);
    }

    private static string ComposeWithSpriteAndGlyphs(string? storedStyle, MetadataV2GeometryType geometryType)
        => VectorTileStyleComposer.Compose(new VectorTileStyleOptions
        {
            StoredMapLibreJson = storedStyle,
            ServiceName = ServiceName,
            SourceId = SourceId,
            TileUrl = TileUrl,
            GeometryType = geometryType,
            SpriteUrl = SpriteUrl,
            GlyphsUrl = GlyphsUrl
        });

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ComposeLayers_TwoLayers_BindsEachLayerToItsSourceLayerInOrder()
    {
        const string storedLineStyle = """
            {
              "version": 8,
              "sources": { "old": { "type": "vector", "url": "https://old/VectorTileServer" } },
              "layers": [
                { "id": "bg", "type": "background", "paint": { "background-color": "#fff" } },
                { "id": "roads", "type": "line", "source": "old", "source-layer": "layer" }
              ]
            }
            """;
        var options = new VectorTileStyleOptions
        {
            ServiceName = ServiceName,
            SourceId = SourceId,
            TileUrl = TileUrl,
            ServiceUrl = ServiceUrl,
        };

        var json = VectorTileStyleComposer.ComposeLayers(options,
        [
            new VectorTileStyleLayer("roads", storedLineStyle, MetadataV2GeometryType.LineString),
            new VectorTileStyleLayer("parcels", null, MetadataV2GeometryType.Polygon),
        ]);

        using var document = JsonDocument.Parse(json);
        var layers = document.RootElement.GetProperty("layers").EnumerateArray().ToArray();
        layers.Select(static layer => layer.GetProperty("id").GetString()).Should().Equal(
            "roads/bg", "roads/roads", "parcels/service-fill", "parcels/service-fill-outline");
        layers.Skip(1).Select(static layer => layer.GetProperty("source-layer").GetString()).Should().Equal(
            "roads", "parcels", "parcels");
        layers.Skip(1).Should().OnlyContain(static layer => layer.GetProperty("source").GetString() == SourceId);
        document.RootElement.GetProperty("sources").EnumerateObject().Select(static source => source.Name)
            .Should().Contain(SourceId);
    }

    private const string StyleWithOwnGeoJson = """
        {
          "version": 8,
          "sources": {
            "old": { "type": "vector", "url": "https://old/VectorTileServer" },
            "notes": { "type": "geojson", "data": { "type": "FeatureCollection", "features": [] } }
          },
          "layers": [
            { "id": "roads", "type": "line", "source": "old", "source-layer": "layer" },
            { "id": "notes", "type": "circle", "source": "notes" }
          ]
        }
        """;

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void Compose_StoredGeoJsonSource_KeepsItsDataBesideTheRewrittenVectorSource()
    {
        using var document = JsonDocument.Parse(ComposeWithSpriteAndGlyphs(StyleWithOwnGeoJson, MetadataV2GeometryType.LineString));

        var sources = document.RootElement.GetProperty("sources");
        AssertIsOwnGeoJson(sources.GetProperty("notes"));
        sources.GetProperty("old").GetProperty("tiles")[0].GetString().Should().Be(TileUrl);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ComposeLayers_StoredGeoJsonSources_StayBoundToTheirOwnLayers()
    {
        var options = new VectorTileStyleOptions { ServiceName = ServiceName, SourceId = SourceId, TileUrl = TileUrl, ServiceUrl = ServiceUrl };

        var json = VectorTileStyleComposer.ComposeLayers(options,
        [
            new VectorTileStyleLayer("roads", StyleWithOwnGeoJson, MetadataV2GeometryType.LineString),
            new VectorTileStyleLayer("paths", StyleWithOwnGeoJson, MetadataV2GeometryType.LineString),
        ]);

        using var document = JsonDocument.Parse(json);
        var sources = document.RootElement.GetProperty("sources");
        sources.EnumerateObject().Select(static source => source.Name).Should().BeEquivalentTo(SourceId, "roads/notes", "paths/notes");
        AssertIsOwnGeoJson(sources.GetProperty("roads/notes"));
        document.RootElement.GetProperty("layers").EnumerateArray()
            .Select(static layer => (layer.GetProperty("source").GetString(), layer.TryGetProperty("source-layer", out var name) ? name.GetString() : null))
            .Should().Equal((SourceId, "roads"), ("roads/notes", null), (SourceId, "paths"), ("paths/notes", null));
    }

    private static void AssertIsOwnGeoJson(JsonElement source)
    {
        source.GetProperty("data").GetProperty("type").GetString().Should().Be("FeatureCollection");
        source.EnumerateObject().Select(static member => member.Name).Should().BeEquivalentTo("type", "data");
    }

    [UnitTest]
    public void Compose_ForeignNonVectorSource_IsDroppedWithItsStyleLayersWhileInlineGeoJsonIsKept()
    {
        const string storedStyle = """
            {
              "version": 8,
              "sources": {
                "service": { "type": "vector", "url": "https://old/VectorTileServer" },
                "inline": { "type": "geojson", "data": { "type": "FeatureCollection", "features": [] } },
                "other-raster": { "type": "raster", "tiles": ["https://other.example/{z}/{x}/{y}.png"] },
                "other-geojson": { "type": "geojson", "data": "https://other.example/data.geojson" }
              },
              "layers": [
                { "id": "roads", "type": "line", "source": "service", "source-layer": "layer" },
                { "id": "inline-pts", "type": "circle", "source": "inline" },
                { "id": "foreign-raster", "type": "raster", "source": "other-raster" },
                { "id": "foreign-geojson", "type": "circle", "source": "other-geojson" }
              ]
            }
            """;

        using var document = JsonDocument.Parse(ComposeWithSpriteAndGlyphs(storedStyle, MetadataV2GeometryType.LineString));
        var sources = document.RootElement.GetProperty("sources");
        sources.EnumerateObject().Select(static s => s.Name).Should().BeEquivalentTo("service", "inline");
        AssertIsOwnGeoJson(sources.GetProperty("inline"));
        document.RootElement.GetProperty("layers").EnumerateArray()
            .Select(static l => l.GetProperty("id").GetString())
            .Should().Equal("roads", "inline-pts");
    }

    [UnitTest]
    public void ComposeLayers_ForeignNonVectorSource_IsDroppedWithItsStyleLayers()
    {
        const string storedStyle = """
            {
              "version": 8,
              "sources": {
                "old": { "type": "vector", "url": "https://old/VectorTileServer" },
                "other-raster": { "type": "raster", "tiles": ["https://other.example/{z}/{x}/{y}.png"] }
              },
              "layers": [
                { "id": "roads", "type": "line", "source": "old", "source-layer": "layer" },
                { "id": "foreign-raster", "type": "raster", "source": "other-raster" }
              ]
            }
            """;
        var options = new VectorTileStyleOptions { ServiceName = ServiceName, SourceId = SourceId, TileUrl = TileUrl, ServiceUrl = ServiceUrl };

        var json = VectorTileStyleComposer.ComposeLayers(options,
        [
            new VectorTileStyleLayer("roads", storedStyle, MetadataV2GeometryType.LineString)
        ]);

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("sources").EnumerateObject().Select(static s => s.Name).Should().Equal(SourceId);
        document.RootElement.GetProperty("layers").EnumerateArray()
            .Select(static l => l.GetProperty("id").GetString())
            .Should().Equal("roads/roads");
    }
}

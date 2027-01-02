// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

[Trait("Component", "Admin")]
public sealed class MapLibreStyleNormalizerTests
{
    private static readonly StyleLayerDescriptor _layer = new StyleLayerDescriptor(7, "Test Layer", MetadataV2GeometryType.Point);

    [UnitTest]
    public void TryNormalize_WithMinimalLayer_AddsHonuaSourceAndSourceLayer()
    {
        var style = ParseJson("""
        {
            "version": 8,
            "layers": [
                {
                    "id": "custom-points",
                    "type": "circle",
                    "paint": {
                        "circle-color": "#ff0000",
                        "circle-radius": 6
                    }
                }
            ]
        }
        """);

        var normalized = MapLibreStyleNormalizer.TryNormalize(style, _layer, out var normalizedJson, out var error);

        normalized.Should().BeTrue(error);
        using var document = JsonDocument.Parse(normalizedJson);
        var root = document.RootElement;
        var sourceId = StyleDefaults.GetSourceId(_layer);
        root.GetProperty("sources").GetProperty(sourceId).GetProperty("type").GetString().Should().Be("vector");
        var layer = root.GetProperty("layers")[0];
        layer.GetProperty("source").GetString().Should().Be(sourceId);
        layer.GetProperty("source-layer").GetString().Should().Be(StyleDefaults.SourceLayerName);
    }

    [UnitTest]
    public void TryNormalize_WithSupportedMatchExpression_ReturnsTrue()
    {
        var style = ParseJson("""
        {
            "version": 8,
            "layers": [
                {
                    "id": "categorized-points",
                    "type": "circle",
                    "paint": {
                        "circle-color": ["match", ["to-string", ["get", "kind"]], "park", "#00ff00", "road", "#ff0000", "#000000"],
                        "circle-radius": ["case", ["has", "rank"], 8, 4]
                    }
                }
            ]
        }
        """);

        var normalized = MapLibreStyleNormalizer.TryNormalize(style, _layer, out _, out var error);

        normalized.Should().BeTrue(error);
    }

    [Theory]
    [InlineData("""
    {
        "version": 8,
        "layers": [
            {
                "type": "circle",
                "paint": { "circle-color": "#ff0000" }
            }
        ]
    }
    """)]
    [InlineData("""
    {
        "version": 8,
        "layers": [
            {
                "id": "missing-type",
                "paint": { "circle-color": "#ff0000" }
            }
        ]
    }
    """)]
    [InlineData("""
    {
        "version": 8,
        "layers": [
            {
                "id": "bad-source-layer",
                "type": "circle",
                "source": "layer-7",
                "source-layer": "wrong-layer",
                "paint": { "circle-color": "#ff0000" }
            }
        ]
    }
    """)]
    [InlineData("""
    {
        "version": 8,
        "layers": [
            {
                "id": "bad-paint-property",
                "type": "circle",
                "paint": { "circle-colour": "#ff0000" }
            }
        ]
    }
    """)]
    [InlineData("""
    {
        "version": 8,
        "layers": [
            {
                "id": "bad-expression",
                "type": "circle",
                "paint": { "circle-color": ["not-an-operator", ["get", "kind"], "#ff0000", "#000000"] }
            }
        ]
    }
    """)]
    [InlineData("""
    {
        "version": 8,
        "layers": [
            {
                "id": "bad-opacity",
                "type": "circle",
                "paint": { "circle-opacity": 2 }
            }
        ]
    }
    """)]
    public void TryNormalize_WithInvalidStyle_ReturnsFalse(string styleJson)
    {
        var style = ParseJson(styleJson);

        var normalized = MapLibreStyleNormalizer.TryNormalize(style, _layer, out _, out var error);

        normalized.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void TryNormalize_WithVectorSourceLayerMissingSourceLayer_ReturnsFalse()
    {
        var style = ParseJson("""
        {
            "version": 8,
            "sources": {
                "external": {
                    "type": "vector",
                    "tiles": ["/tiles/external/{z}/{x}/{y}.mvt"]
                }
            },
            "layers": [
                {
                    "id": "external-layer",
                    "type": "circle",
                    "source": "external",
                    "paint": { "circle-color": "#ff0000" }
                },
                {
                    "id": "honua-layer",
                    "type": "circle",
                    "source": "layer-7",
                    "paint": { "circle-color": "#00ff00" }
                }
            ]
        }
        """);

        var normalized = MapLibreStyleNormalizer.TryNormalize(style, _layer, out _, out var error);

        normalized.Should().BeFalse();
        error.Should().Contain("source-layer");
    }

    [UnitTheory]
    [InlineData("steelblue")]
    [InlineData("cyan")]
    [InlineData("transparent")]
    [InlineData("#ff000080")]
    [InlineData("#f008")]
    [InlineData("rgb(255, 0, 0)")]
    [InlineData("rgb(0.5, 0.5, 0.5)")]
    [InlineData("rgba(255, 0, 0, 0.5)")]
    [InlineData("rgb(255 0 0 / 0.5)")]
    [InlineData("rgb(255 0 0 / 50%)")]
    [InlineData("rgb(100%, 60%, 20%)")]
    [InlineData("hsl(120, 100%, 50%)")]
    [InlineData("hsl(120 100% 50%)")]
    [InlineData("hsl(120deg 100% 50% / 50%)")]
    [InlineData("hsl(0.5turn 100% 50%)")]
    public void TryNormalize_ValidCssColor4Literal_MatchesStyleAndRenderingParsers(string color)
    {
        var style = CircleColorStyle(color);

        MapLibreStyleNormalizer.TryNormalize(style, _layer, out _, out var error).Should().BeTrue(error);
        StyleJsonUtilities.TryParseMapLibreColor(color, out _).Should().BeTrue();
        ExpressionEvaluator.TryParseColor(color, out _).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("rgb(255 0 0 0.5)")]
    [InlineData("hsl(120 100% 50% 0.5)")]
    [InlineData("rgb(255/0/0)")]
    [InlineData("rgb(255,0,0,)")]
    [InlineData("rgb(255, 0, 0 / 0.5)")]
    [InlineData("rgb(50%%, 0%, 0%)")]
    [InlineData("rgba(255, 0, 0, invalid)")]
    [InlineData("hsl(120, 100, 50)")]
    [InlineData("ff0000")]
    public void TryNormalize_MalformedCssColorLiteral_RejectedByValidatorAndParsers(string color)
    {
        var style = CircleColorStyle(color);

        MapLibreStyleNormalizer.TryNormalize(style, _layer, out _, out _).Should().BeFalse();
        StyleJsonUtilities.TryParseMapLibreColor(color, out _).Should().BeFalse();
        ExpressionEvaluator.TryParseColor(color, out _).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("rgba(255, 0, 0, 2)", 255)]
    [InlineData("rgba(255, 0, 0, 1.5)", 255)]
    [InlineData("rgb(255 0 0 / 150%)", 255)]
    [InlineData("rgb(255 0 0 / -10%)", 0)]
    public void TryParseColor_OutOfRangeAlpha_ClampsInStyleAndRenderingParsers(string color, byte expectedAlpha)
    {
        StyleJsonUtilities.TryParseMapLibreColor(color, out var styleColor).Should().BeTrue();
        styleColor.A.Should().Be(expectedAlpha);
        ExpressionEvaluator.TryParseColor(color, out var renderColor).Should().BeTrue();
        renderColor.Alpha.Should().Be(expectedAlpha);
    }

    private static JsonElement CircleColorStyle(string color)
        => ParseJson($$$"""{"version":8,"layers":[{"id":"c","type":"circle","paint":{"circle-color":{{{JsonSerializer.Serialize(color)}}}}}]}""");

    private static JsonElement ParseJson(string json)
        => JsonSerializer.Deserialize<JsonElement>(json);
}

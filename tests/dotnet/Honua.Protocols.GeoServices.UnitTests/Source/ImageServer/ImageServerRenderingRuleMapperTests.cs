// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Rasters.Warp;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Xunit;

namespace Honua.Protocols.GeoServices.Tests.Source.ImageServer;

[Protocol(TestProtocols.ImageServer)]
[Operation(Operations.Export)]
public sealed class ImageServerRenderingRuleMapperTests
{
    // protects=Stretch + catalog NamedColorRamp uses the catalog id and matches legacy ImageServer output; fails_when=stretch bounds
    // or elevation/red-to-green anchors drift from legacy Stretch + Colormap; no_claim=PostGIS SQL generation itself.
    [UnitTheory]
    [InlineData("Elevation")]
    [InlineData("Red to Green")]
    public void TryMapJson_StretchAndCatalogNamedColorRamp_UsesCatalogNameAndMatchesLegacyOutput(string rampName)
    {
        var mapped = ImageServerRenderingRuleMapper.TryMapJson(BuildNamedRampRuleJson(rampName));

        mapped.Status.Should().Be(ImageServerRenderingRuleSpecStatus.Mapped);
        var spec = mapped.Spec!;
        spec.IsDefault.Should().BeFalse();
        spec.Rescale.Should().Equal(new RasterRescaleRange(100, 1100));
        spec.ColormapName.Should().Be(rampName.ToLowerInvariant());
        spec.Colormap.Should().BeNull();

        NamedColorRamp.TryResolve(rampName, out var legacyColormap).Should().BeTrue();
        AssertStretchColormapParity(spec, legacyColormap, new RasterRescaleRange(100, 1100));
    }

    // protects=Stretch + Viridis NamedColorRamp preserves GSR anchor parity even where matplotlib overrides viridis; fails_when=mapped
    // output drifts from legacy NamedColorRamp Viridis stops; no_claim=TiTiler colormapName=viridis requests.
    [UnitTest]
    public void TryMapJson_StretchAndViridisNamedColorRamp_SamplesLegacyAnchorsAndMatchesLegacyOutput()
    {
        var mapped = ImageServerRenderingRuleMapper.TryMapJson(BuildNamedRampRuleJson("Viridis"));

        mapped.Status.Should().Be(ImageServerRenderingRuleSpecStatus.Mapped);
        var spec = mapped.Spec!;
        spec.ColormapName.Should().BeNull();
        spec.Colormap.Should().NotBeNull();

        NamedColorRamp.TryResolve("Viridis", out var legacyColormap).Should().BeTrue();
        AssertStretchColormapParity(spec, legacyColormap, new RasterRescaleRange(100, 1100));
    }

    // protects=Stretch + explicit Colormap stops renders identically to legacy interpolated ST_ColorMap; fails_when=sparse stops
    // leave uncolored pixels or diverge from linear interpolation; no_claim=un-stretched discrete colormaps.
    [UnitTest]
    public void TryMapJson_StretchAndExplicitColormapStops_RendersByteIdenticalToLegacyImageServer()
    {
        const string json = """
            {
              "rasterFunction": "Colormap",
              "rasterFunctionArguments": {
                "Colormap": [[0, 10, 20, 30, 255], [128, 200, 180, 40, 255], [255, 250, 250, 250, 255]],
                "Raster": {
                  "rasterFunction": "Stretch",
                  "rasterFunctionArguments": {
                    "StretchType": 5,
                    "Statistics": [[0, 1000, 500, 150]]
                  }
                }
              }
            }
            """;

        var mapped = ImageServerRenderingRuleMapper.TryMapJson(json);

        mapped.Status.Should().Be(ImageServerRenderingRuleSpecStatus.Mapped);
        var legacy = new RasterColormap
        {
            Entries =
            [
                new RasterColormapEntry(0, 10, 20, 30, 255),
                new RasterColormapEntry(128, 200, 180, 40, 255),
                new RasterColormapEntry(255, 250, 250, 250, 255),
            ],
        };
        AssertStretchColormapParity(mapped.Spec!, legacy, new RasterRescaleRange(0, 1000));
    }

    // protects=Stretch + inline algorithmic Colorramp maps cleanly and matches legacy interpolated colors; fails_when=algorithmic
    // gradient stops fail to map or diverge in output RGBA; no_claim=random colorramps which remain 501.
    [UnitTest]
    public void TryMapJson_StretchAndInlineAlgorithmicColorramp_MatchesLegacyOutput()
    {
        const string json = """
            {
              "rasterFunction": "Colormap",
              "rasterFunctionArguments": {
                "Colorramp": {
                  "type": "algorithmic",
                  "fromColor": [0, 0, 0],
                  "toColor": [255, 255, 255]
                },
                "Raster": {
                  "rasterFunction": "Stretch",
                  "rasterFunctionArguments": {
                    "StretchType": 5
                  }
                }
              }
            }
            """;

        var mapped = ImageServerRenderingRuleMapper.TryMapJson(json, [new RasterRescaleRange(50, 250)]);

        mapped.Status.Should().Be(ImageServerRenderingRuleSpecStatus.Mapped);
        var legacyDocument = JsonSerializer.Deserialize(json, ImageServerJsonContext.Default.RasterFunctionDocument)!;
        var legacyColormap = ImageServerRasterFunctionPlanner.MapRenderingRule(legacyDocument).Colormap!;
        AssertStretchColormapParity(mapped.Spec!, legacyColormap, new RasterRescaleRange(50, 250));
    }

    // protects=BandArithmetic + Stretch + Colormap lowers to the same canonical RasterRenderSpec as TiTiler query params; fails_when=NDVI,
    // NDWI, or SAVI expression AST or CanonicalHash differs from infix parsing; no_claim=unsupported BandArithmetic methods.
    [UnitTheory]
    [InlineData(1, "4 3", "(b4-b3)/(b4+b3)")]
    [InlineData(18, "4 2", "(b2-b4)/(b2+b4)")]
    [InlineData(2, "4 3 0.5", "((b4-b3)*1.5)/(b4+b3+0.5)")]
    public void TryMapJson_BandArithmeticWithStretchAndColormap_MatchesCanonicalInfixSpecHash(
        int method,
        string bandIndexes,
        string expectedInfix)
    {
        var json = $$"""
            {
              "rasterFunction": "Colormap",
              "rasterFunctionArguments": {
                "ColorrampName": "Elevation",
                "Raster": {
                  "rasterFunction": "Stretch",
                  "rasterFunctionArguments": {
                    "StretchType": 5,
                    "Statistics": [[-1, 1, 0, 0.5]],
                    "Raster": {
                      "rasterFunction": "BandArithmetic",
                      "rasterFunctionArguments": {
                        "Method": {{method}},
                        "BandIndexes": "{{bandIndexes}}"
                      }
                    }
                  }
                }
              }
            }
            """;

        var mapped = ImageServerRenderingRuleMapper.TryMapJson(json);
        var bound = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["expression"] = [expectedInfix],
            ["rescale"] = ["-1,1"],
            ["colormapName"] = ["elevation"],
        });

        mapped.Status.Should().Be(ImageServerRenderingRuleSpecStatus.Mapped);
        bound.IsSuccess.Should().BeTrue();
        mapped.Spec!.CanonicalHash.Should().Be(bound.Spec!.CanonicalHash);
    }

    // protects=BandArithmetic over ExtractBand remaps operand bands into source band numbers; fails_when=inner ExtractBand
    // reordering is dropped before lowering; no_claim=out-of-bounds source bands.
    [UnitTest]
    public void TryMapJson_BandArithmeticOverExtractBand_RemapsOperandsToSourceBands()
    {
        const string json = """
            {
              "rasterFunction": "Stretch",
              "rasterFunctionArguments": {
                "StretchType": 5,
                "Statistics": [[-1, 1, 0, 0.5]],
                "Raster": {
                  "rasterFunction": "BandArithmetic",
                  "rasterFunctionArguments": {
                    "Method": 1,
                    "BandIndexes": "2 1",
                    "Raster": {
                      "rasterFunction": "ExtractBand",
                      "rasterFunctionArguments": {
                        "BandIds": [2, 3]
                      }
                    }
                  }
                }
              }
            }
            """;

        var mapped = ImageServerRenderingRuleMapper.TryMapJson(json);
        var expected = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["expression"] = ["(b4-b3)/(b4+b3)"],
            ["rescale"] = ["-1,1"],
        });

        mapped.Status.Should().Be(ImageServerRenderingRuleSpecStatus.Mapped);
        mapped.Spec!.CanonicalHash.Should().Be(expected.Spec!.CanonicalHash);
    }

    // protects=no-op renderingRule documents map to the default spec with null hash; fails_when=Identity or StretchType 0
    // hashes as a custom render spec; no_claim=non-default rules.
    [UnitTheory]
    [InlineData("""{"rasterFunction":"Identity"}""")]
    [InlineData("""{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":0}}""")]
    public void TryMapJson_NoOpRules_ReturnDefaultSpecWithNullHash(string json)
    {
        var result = ImageServerRenderingRuleMapper.TryMapJson(json);

        result.Status.Should().Be(ImageServerRenderingRuleSpecStatus.Mapped);
        result.Spec!.IsDefault.Should().BeTrue();
        result.Spec.CanonicalHash.Should().BeNull();
    }

    // protects=mapped, deferred, unsupported, and invalid renderingRule categories route cleanly; fails_when=HistogramEqualize maps
    // instead of returning NotImplemented or Clip/Hillshade fail instead of deferring; no_claim=execution of deferred legacy rules.
    [UnitTheory]
    [InlineData("""{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[2,1,0]}}""", "Mapped")]
    [InlineData("""{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}""", "DeferredToLegacy")]
    [InlineData("""{"rasterFunction":"Hillshade"}""", "DeferredToLegacy")]
    [InlineData("""{"rasterFunction":"Clip","rasterFunctionArguments":{"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5}}}""", "DeferredToLegacy")]
    [InlineData("""{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":4}}""", "NotImplemented")]
    [InlineData("""{"rasterFunction":"UnknownFunc"}""", "Invalid")]
    [InlineData("{not-json", "Invalid")]
    public void TryMapJson_RuleCategories_ReturnExpectedStatus(string json, string expectedStatusName)
    {
        var expectedStatus = Enum.Parse<ImageServerRenderingRuleSpecStatus>(expectedStatusName);
        var result = ImageServerRenderingRuleMapper.TryMapJson(json);

        result.Status.Should().Be(expectedStatus);
        if (expectedStatus == ImageServerRenderingRuleSpecStatus.Mapped)
        {
            result.Spec!.IsDefault.Should().BeFalse();
            result.Spec.CanonicalHash.Should().NotBeNullOrWhiteSpace();
        }
    }

    private static string BuildNamedRampRuleJson(string rampName) => $$"""
        {
          "rasterFunction": "Colormap",
          "rasterFunctionArguments": {
            "ColorrampName": "{{rampName}}",
            "Raster": {
              "rasterFunction": "Stretch",
              "rasterFunctionArguments": {
                "StretchType": 5,
                "Statistics": [[100, 1100, 600, 200]]
              }
            }
          }
        }
        """;

    private static void AssertStretchColormapParity(RasterRenderSpec spec, RasterColormap legacyColormap, RasterRescaleRange range)
    {
        var samples = Enumerable.Range(0, 260)
            .Select(i => range.Min - 20 + (i * (range.Max - range.Min + 40) / 259.0))
            .ToArray();
        var actualRgba = RasterBlockRenderer.RenderRgba(CreateBlock(samples), spec, default);

        for (var i = 0; i < samples.Length; i++)
        {
            var stretchedByte = (byte)Math.Clamp((samples[i] - range.Min) * 255.0 / (range.Max - range.Min), 0.0, 255.0);
            var (r, g, b, a) = RasterColormapInterpolator.At(legacyColormap, stretchedByte);
            actualRgba.AsSpan(i * 4, 4).ToArray().Should().Equal(
                [r, g, b, a],
                "sample {0} (stretched {1}) must match legacy Stretch+Colormap output",
                samples[i],
                stretchedByte);
        }
    }

    private static RasterBlock CreateBlock(double[] samples) => new()
    {
        Width = samples.Length,
        Height = 1,
        Bands = [samples],
        Mask = Enumerable.Repeat(byte.MaxValue, samples.Length).ToArray(),
        SourceSampleType = RasterSampleType.Floating32,
        BandNames = ["b1"],
    };
}

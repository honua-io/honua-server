// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.GeoServices.Tests.Source.ImageServer;

public sealed class ImageServerRenderingRuleMappingTests
{
    private static RasterFunctionDocument Parse(string json)
        => JsonSerializer.Deserialize(json, ImageServerJsonContext.Default.RasterFunctionDocument)!;

    [UnitTest]
    public void MapRenderingRule_MinMaxStretch_MapsToMinMax()
    {
        var document = Parse(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch.Should().NotBeNull();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
    }

    [UnitTest]
    public void MapRenderingRule_StandardDeviation_CapturesSigmaCount()
    {
        var document = Parse(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":3,"NumberOfStandardDeviations":3}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.StandardDeviation);
        mapping.Stretch!.Value.NumberOfStandardDeviations.Should().Be(3);
    }

    [UnitTest]
    public void MapRenderingRule_PercentClip_CapturesPercentages()
    {
        var document = Parse(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":6,"MinPercent":0.5,"MaxPercent":1.5}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.PercentClip);
        mapping.Stretch!.Value.MinPercent.Should().Be(0.5);
        mapping.Stretch!.Value.MaxPercent.Should().Be(1.5);
    }

    [UnitTest]
    public void MapRenderingRule_StretchWithStatistics_CapturesPerBandBounds()
    {
        var document = Parse(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5,"Statistics":[[12,240,128,40],[3,199,90,30]]}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch!.Value.StatisticsMin.Should().Equal(12, 3);
        mapping.Stretch!.Value.StatisticsMax.Should().Equal(240, 199);
    }

    [UnitTest]
    public void MapRenderingRule_NestedIdentityStretch_ResolvesInnerStretch()
    {
        var document = Parse(
            """{"rasterFunction":"Identity","rasterFunctionArguments":{"Raster":{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
    }

    [UnitTest]
    public void MapRenderingRule_IdentityOnly_IsExecutableNoOp()
    {
        var document = Parse("""{"rasterFunction":"Identity"}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch.Should().BeNull();
    }

    [UnitTest]
    public void MapRenderingRule_StretchTypeNone_IsExecutableNoOp()
    {
        var document = Parse(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":0}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch.Should().BeNull();
    }

    [UnitTest]
    public void MapRenderingRule_HistogramEqualizeStretch_IsNotImplemented()
    {
        var document = Parse(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":4}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeTrue();
    }

    [UnitTest]
    public void MapRenderingRule_ClipWithEmptyRings_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClippingGeometry":{"rings":[]}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Reason.Should().Contain("Clip geometry");
    }

    [UnitTest]
    public void MapRenderingRule_UnknownFunction_IsInvalid()
    {
        var document = Parse("""{"rasterFunction":"TotallyMadeUpFunction"}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_HillshadeDefaults_ResolvesTerrainFunction()
    {
        var document = Parse("""{"rasterFunction":"Hillshade"}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Terrain.Should().NotBeNull();
        var terrain = mapping.Terrain!.Value;
        terrain.Method.Should().Be(RasterTerrainMethod.Hillshade);
        // GSR defaults: azimuth 315, altitude 45, z-factor 1, band 1.
        terrain.AzimuthDegrees.Should().Be(315.0);
        terrain.AltitudeDegrees.Should().Be(45.0);
        terrain.Band.Should().Be(1);
    }

    [UnitTest]
    public void MapRenderingRule_HillshadeWithArguments_CapturesAzimuthAltitudeBand()
    {
        var document = Parse(
            """{"rasterFunction":"Hillshade","rasterFunctionArguments":{"Azimuth":270,"Altitude":30,"ZFactor":2,"BandId":2}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        var terrain = mapping.Terrain!.Value;
        terrain.AzimuthDegrees.Should().Be(270);
        terrain.AltitudeDegrees.Should().Be(30);
        terrain.ZFactor.Should().Be(2);
        // 0-based BandId 2 -> 1-based band 3.
        terrain.Band.Should().Be(3);
    }

    [UnitTest]
    public void MapRenderingRule_Slope_ResolvesSlopeTerrain()
    {
        var document = Parse("""{"rasterFunction":"Slope"}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Terrain!.Value.Method.Should().Be(RasterTerrainMethod.Slope);
    }

    [UnitTest]
    public void MapRenderingRule_Aspect_ResolvesAspectTerrain()
    {
        var document = Parse("""{"rasterFunction":"Aspect"}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Terrain!.Value.Method.Should().Be(RasterTerrainMethod.Aspect);
    }

    [UnitTest]
    public void MapRenderingRule_HillshadeAzimuthOutOfRange_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"Hillshade","rasterFunctionArguments":{"Azimuth":400}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Reason.Should().Contain("Azimuth");
    }

    [UnitTest]
    public void MapRenderingRule_BandArithmeticAndTerrainCombined_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"Hillshade","rasterFunctionArguments":{"Raster":{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1,"BandIndexes":"2 1"}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Reason.Should().Contain("cannot combine");
    }

    [UnitTest]
    public void MapRenderingRule_BandArithmeticNdwi_MapsNirGreenOrdering()
    {
        var document = Parse(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":18,"BandIndexes":"4 2"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        var bandArithmetic = mapping.BandArithmetic!.Value;
        bandArithmetic.Method.Should().Be(RasterBandArithmeticMethod.Ndwi);
        // "NIR Green": the formula subtracts NIR from green, so green is the first operand.
        bandArithmetic.InfraredBand.Should().Be(2);
        bandArithmetic.VisibleBand.Should().Be(4);
    }

    [UnitTest]
    public void MapRenderingRule_BandArithmeticSavi_MapsNirRedOrdering()
    {
        var document = Parse(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":2,"BandIndexes":"4 3 0.5"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        var bandArithmetic = mapping.BandArithmetic!.Value;
        bandArithmetic.Method.Should().Be(RasterBandArithmeticMethod.Savi);
        // SAVI: [visible, infrared] -> visible (index 2, 1-based 3) is VisibleBand (rast2),
        // infrared (index 3, 1-based 4) is InfraredBand (rast1).
        bandArithmetic.VisibleBand.Should().Be(3);
        bandArithmetic.InfraredBand.Should().Be(4);
    }

    [UnitTest]
    public void MapRenderingRule_StretchWithoutStretchType_DefaultsToMinMax()
    {
        // GSR applies a default (min-max / DRA) display stretch when a Stretch function
        // carries no explicit StretchType, so a bare Stretch renders instead of 400-ing.
        var document = Parse("""{"rasterFunction":"Stretch","rasterFunctionArguments":{}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Stretch.Should().NotBeNull();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
    }

    [UnitTest]
    public void MapRenderingRule_BareStretchNoArguments_DefaultsToMinMax()
    {
        // The GSR SDK certification harness sends exactly this renderingRule; it must render
        // (a supported MinMax stretch) rather than be rejected as a malformed chain.
        var document = Parse("""{"rasterFunction":"Stretch"}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Stretch.Should().NotBeNull();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
    }

    [UnitTest]
    public void MapRenderingRule_Colormap_MapsExplicitStops()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[0,0,0,0],[255,255,255,255]]}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Colormap.Should().NotBeNull();
        mapping.Colormap!.Entries.Should().HaveCount(2);
        mapping.Colormap.Entries[0].Should().Be(new RasterColormapEntry(0, 0, 0, 0, 255));
        mapping.Colormap.Entries[1].Should().Be(new RasterColormapEntry(255, 255, 255, 255, 255));
    }

    [UnitTest]
    public void MapRenderingRule_ColormapWrappingStretch_ResolvesBoth()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[0,0,0,0],[1,255,0,0]],"Raster":{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
        mapping.Colormap!.Entries.Should().HaveCount(2);
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByKnownName_ResolvesNamedRamp()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"ColorrampName":"Elevation"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Colormap.Should().NotBeNull();
        mapping.Colormap!.Entries.Should().HaveCountGreaterThan(1);
        // Anchors span the 0..255 display range, low to high.
        mapping.Colormap.Entries[0].Value.Should().Be(0);
        mapping.Colormap.Entries[^1].Value.Should().Be(255);
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByKnownName_IsCaseInsensitive()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"ColorrampName":"red to green"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Colormap.Should().NotBeNull();
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByUnknownName_IsNotImplemented()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"ColorrampName":"Totally Made Up Ramp"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeTrue();
        mapping.Reason.Should().Contain("ColorrampName");
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByInlineAlgorithmicColorramp_ResolvesGradient()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"algorithmic","fromColor":[0,0,0],"toColor":[255,255,255],"algorithm":"esriHSVAlgorithm"}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Colormap.Should().NotBeNull();
        mapping.Colormap!.Entries.Should().HaveCountGreaterThan(1);
        // Anchors span the same 0..255 display range the named-ramp path uses, low to high.
        mapping.Colormap.Entries[0].Value.Should().Be(0);
        mapping.Colormap.Entries[^1].Value.Should().Be(255);
        mapping.Colormap.Entries.Should().BeInAscendingOrder(static e => e.Value);
        // The gradient reflects the fromColor -> toColor endpoints (black -> white).
        var first = mapping.Colormap.Entries[0];
        (first.Red, first.Green, first.Blue).Should().Be(((byte)0, (byte)0, (byte)0));
        var last = mapping.Colormap.Entries[^1];
        (last.Red, last.Green, last.Blue).Should().Be(((byte)255, (byte)255, (byte)255));
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByInlineMultipartColorramp_ResolvesConcatenatedGradient()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"multipart","colorRamps":[{"type":"algorithmic","fromColor":[0,0,0],"toColor":[255,0,0],"algorithm":"esriCIELabAlgorithm"},{"type":"algorithmic","fromColor":[255,0,0],"toColor":[255,255,0],"algorithm":"esriCIELabAlgorithm"}]}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Colormap.Should().NotBeNull();
        mapping.Colormap!.Entries.Should().HaveCountGreaterThan(2);
        mapping.Colormap.Entries[0].Value.Should().Be(0);
        mapping.Colormap.Entries[^1].Value.Should().Be(255);
        mapping.Colormap.Entries.Should().BeInAscendingOrder(static e => e.Value);
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByInlineColorrampWrappingStretch_ResolvesBoth()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"algorithmic","fromColor":[0,0,0],"toColor":[255,255,255]},"Raster":{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
        mapping.Colormap!.Entries.Should().HaveCountGreaterThan(1);
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByRandomColorramp_IsNotImplemented()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"random","fromColor":[0,0,0],"toColor":[255,255,255]}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeTrue();
        mapping.Reason.Should().Contain("random");
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByUnknownAlgorithm_IsNotImplemented()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"algorithmic","fromColor":[0,0,0],"toColor":[255,255,255],"algorithm":"esriMadeUpAlgorithm"}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeTrue();
        mapping.Reason.Should().Contain("algorithm");
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByInlineColorrampMissingColors_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"algorithmic","fromColor":[0,0,0]}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Reason.Should().Contain("toColor");
    }

    [UnitTest]
    public void MapRenderingRule_ColormapByUnknownColorrampType_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"totallyMadeUp","fromColor":[0,0,0],"toColor":[255,255,255]}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Reason.Should().Contain("type");
    }

    [UnitTest]
    public void MapRenderingRule_ClipPolygon_ResolvesClipRegionWithSrid()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClippingGeometry":{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]],"spatialReference":{"wkid":3857}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.ClipRegion.Should().NotBeNull();
        var clipRegion = mapping.ClipRegion!.Value;
        clipRegion.Srid.Should().Be(3857);
        clipRegion.Geometry.Should().NotBeEmpty();
    }

    [UnitTest]
    public void MapRenderingRule_ClipExtent_ResolvesClipRegion()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5,"spatialReference":{"wkid":4326}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.ClipRegion.Should().NotBeNull();
    }

    [UnitTest]
    public void MapRenderingRule_ClipInsideType_ResolvesInvertedClip()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClippingType":1,"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.ClipRegion.Should().NotBeNull();
        mapping.ClipRegion!.Value.Inverted.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_ClipKeepInsideType_ResolvesNonInvertedClip()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClipType":1,"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.ClipRegion!.Value.Inverted.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_ClipType2_KeepsOutside()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClippingType":2,"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.ClipRegion!.Value.Inverted.Should().BeTrue();
    }

    [UnitTest]
    public void MapRenderingRule_ClipTypeOnlyOutside_KeepsOutside()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClipType":2,"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.ClipRegion!.Value.Inverted.Should().BeTrue();
    }

    [UnitTest]
    public void MapRenderingRule_ClipUnknownType_IsNotImplemented()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClippingType":9,"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_ClipTypeZero_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClippingType":0,"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_ClipWithoutGeometry_IsInvalid()
    {
        var document = Parse("""{"rasterFunction":"Clip","rasterFunctionArguments":{}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_ExtractBand_ShiftsToOneBasedBands()
    {
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[2,1,0]}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        // 0-based [2,1,0] -> 1-based [3,2,1], order preserved.
        mapping.Bands.Should().Equal(3, 2, 1);
    }

    [UnitTest]
    public void MapRenderingRule_ExtractBandWrappingStretch_ResolvesBoth()
    {
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[0,1,2],"Raster":{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Bands.Should().Equal(1, 2, 3);
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
    }

    [UnitTest]
    public void MapRenderingRule_NestedExtractBand_ComposesOuterIndexIntoInnerSelection()
    {
        // Inner 0-based [2,0] emits source bands 3 then 1. Outer 0-based [1]
        // takes the second of those, source band 1, rather than both.
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[1],"Raster":{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[2,0]}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Bands.Should().Equal(1);
    }

    [UnitTheory]
    [InlineData("Hillshade", RasterTerrainMethod.Hillshade)]
    [InlineData("Slope", RasterTerrainMethod.Slope)]
    [InlineData("Aspect", RasterTerrainMethod.Aspect)]
    public void MapRenderingRule_TerrainBetweenExtractBands_PreservesTheInnerSelection(
        string function,
        RasterTerrainMethod method)
    {
        // Outer 0-based [0] selects the single terrain output. BandId 1 reads the
        // second band of inner 0-based [2,0] (source bands 3 then 1). Composing the
        // outer index into that selection would keep only source band 3 and leave
        // the terrain pointed at a band ST_Band no longer emits.
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[0],"Raster":{"rasterFunction":"TERRAIN","rasterFunctionArguments":{"BandId":1,"Raster":{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[2,0]}}}}}}"""
            .Replace("TERRAIN", function, StringComparison.Ordinal));

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Bands.Should().Equal(3, 1);
        mapping.Terrain!.Value.Method.Should().Be(method);
        mapping.Terrain!.Value.Band.Should().Be(2);
    }

    [UnitTest]
    public void MapRenderingRule_ExtractBandPastTerrainOutput_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[1],"Raster":{"rasterFunction":"Hillshade","rasterFunctionArguments":{"BandId":1,"Raster":{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[2,0]}}}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Reason.Should().Contain("outside");
    }

    [UnitTest]
    public void MapRenderingRule_NestedExtractBand_RejectsIndexPastInnerSelection()
    {
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[1],"Raster":{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[0]}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Reason.Should().Contain("outside");
    }

    [UnitTest]
    public void MapRenderingRule_ExtractBandByName_IsNotImplemented()
    {
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandNames":["Red","Green"]}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeTrue();
    }

    [UnitTest]
    public void MapRenderingRule_ExtractBandWithEmptyIds_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[]}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_ExtractBandWithNegativeId_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[-1,0]}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_ExtractBandWithoutIds_IsInvalid()
    {
        var document = Parse("""{"rasterFunction":"ExtractBand","rasterFunctionArguments":{}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_BandArithmeticNdvi_MapsNirRedOrdering()
    {
        var document = Parse(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1,"BandIndexes":"4 3"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.BandArithmetic.Should().NotBeNull();
        var bandArithmetic = mapping.BandArithmetic!.Value;
        bandArithmetic.VisibleBand.Should().Be(3);
        bandArithmetic.InfraredBand.Should().Be(4);
        bandArithmetic.Method.Should().Be(RasterBandArithmeticMethod.Ndvi);
    }

    [UnitTest]
    public void MapRenderingRule_BandArithmeticDefaultsToNdviWhenMethodOmitted()
    {
        var document = Parse(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"BandIndexes":"2 1"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        var bandArithmetic = mapping.BandArithmetic!.Value;
        bandArithmetic.Method.Should().Be(RasterBandArithmeticMethod.Ndvi);
        bandArithmetic.VisibleBand.Should().Be(1);
        bandArithmetic.InfraredBand.Should().Be(2);
    }

    [UnitTest]
    public void MapRenderingRule_BandArithmeticAcceptsBandIDsAlias()
    {
        var document = Parse(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1,"BandIDs":"2 1"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.BandArithmetic.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("""{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":0,"BandIndexes":"(B1 + B2) / B3"}}""")]
    [InlineData("""{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":3,"BandIndexes":"4 3 0.33 0.5 1.5"}}""")]
    [InlineData("""{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":2,"BandIndexes":"4 3 0.33"}}""")]
    public void MapRenderingRule_BandArithmeticFormulaTheStoreLacks_IsNotImplemented(string renderingRule)
    {
        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(Parse(renderingRule));

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeTrue();
    }

    [UnitTest]
    public void MapRenderingRule_BandArithmeticWithoutBandIndexes_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_BandArithmeticWithWrongBandCount_IsInvalid()
    {
        var document = Parse(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1,"BandIndexes":"1 2 3"}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
        mapping.Reason.Should().Contain("exactly two");
    }

    [UnitTheory]
    [InlineData("\"-1 1\"")]
    [InlineData("\"0 1\"")]
    [InlineData("\"NIR Red\"")]
    [InlineData("\"4 99999999999\"")]
    [InlineData("\"\"")]
    [InlineData("[4,3]")]
    [InlineData("null")]
    public void MapRenderingRule_BandArithmeticWithInvalidBandIndexes_IsInvalid(string bandIndexes)
    {
        var document = Parse(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1,"BandIndexes":""" + bandIndexes + "}}");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_StretchWrappingBandArithmetic_ResolvesBoth()
    {
        var document = Parse(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5,"Statistics":[[-1,1]],"Raster":{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1,"BandIndexes":"2 1"}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
        mapping.BandArithmetic.Should().NotBeNull();
        var bandArithmetic = mapping.BandArithmetic!.Value;
        bandArithmetic.VisibleBand.Should().Be(1);
        bandArithmetic.InfraredBand.Should().Be(2);
    }

    [UnitTest]
    public void MapRenderingRule_StretchWrappingStretch_UsesTheOuterStretch()
    {
        var document = Parse(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":6,"MinPercent":2,"MaxPercent":3,"Raster":{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Stretch!.Value.StretchType.Should().Be(RasterStretchType.PercentClip);
        mapping.Stretch!.Value.MinPercent.Should().Be(2);
        mapping.Stretch!.Value.MaxPercent.Should().Be(3);
    }

    [UnitTest]
    public void MapRenderingRule_ColormapWrappingColormap_UsesTheOuterColormap()
    {
        var document = Parse(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[1,10,20,30]],"Raster":{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[2,40,50,60]]}}}}""");

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        mapping.Supported.Should().BeTrue();
        mapping.Colormap!.Entries.Should().ContainSingle().Which.Red.Should().Be(10);
    }

    [UnitTheory]
    [InlineData(
        """{"rasterFunction":"Hillshade","rasterFunctionArguments":{"Raster":{"rasterFunction":"Slope"}}}""")]
    [InlineData(
        """{"rasterFunction":"Clip","rasterFunctionArguments":{"Extent":{"xmin":0,"ymin":0,"xmax":1,"ymax":1},"Raster":{"rasterFunction":"Clip","rasterFunctionArguments":{"Extent":{"xmin":0,"ymin":0,"xmax":5,"ymax":5}}}}}""")]
    [InlineData(
        """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1,"BandIndexes":"2 1","Raster":{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":2,"BandIndexes":"2 1"}}}}""")]
    public void MapRenderingRule_NestedStepThatCannotBeDropped_IsNotImplemented(string renderingRule)
    {
        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(Parse(renderingRule));

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("""{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[10,"red",200,100]]}}""")]
    [InlineData("""{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[10,null,200,100]]}}""")]
    [InlineData("""{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[10,true,200,100]]}}""")]
    [InlineData("""{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[10,{},200,100]]}}""")]
    [InlineData("""{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[10,100,200,100,"opaque"]]}}""")]
    public void MapRenderingRule_ColormapWithNonNumericChannel_IsInvalid(string renderingRule)
    {
        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(Parse(renderingRule));

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }
}

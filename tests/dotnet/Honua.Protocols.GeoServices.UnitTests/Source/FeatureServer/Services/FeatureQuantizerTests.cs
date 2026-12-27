// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.GeoServices.Tests.Source.FeatureServer.Services;

public sealed class FeatureQuantizerTests
{
    private const string UpperLeftJson =
        """{"mode":"view","originPosition":"upperLeft","tolerance":1,"extent":{"xmin":0,"ymin":0,"xmax":100,"ymax":100}}""";

    private static QuantizationTransform Parse(string json)
    {
        var result = FeatureQuantizer.Parse(json);
        result.Error.Should().BeNull();
        result.Transform.Should().NotBeNull();
        return result.Transform!;
    }

    [UnitTest]
    public void Parse_Absent_ReturnsNullTransform()
    {
        var result = FeatureQuantizer.Parse(null);
        result.Error.Should().BeNull();
        result.Transform.Should().BeNull();
    }

    [UnitTest]
    public void Parse_UpperLeft_AnchorsTranslateAtExtentTopLeft()
    {
        var transform = Parse(
            """{"originPosition":"upperLeft","tolerance":1.5,"extent":{"xmin":10,"ymin":20,"xmax":110,"ymax":120}}""");

        transform.OriginPosition.Should().Be(QuantizationTransform.UpperLeft);
        transform.ScaleX.Should().Be(1.5);
        transform.ScaleY.Should().Be(1.5);
        transform.TranslateX.Should().Be(10);
        transform.TranslateY.Should().Be(120); // ymax for upperLeft
    }

    [UnitTest]
    public void Parse_LowerLeft_AnchorsTranslateAtExtentBottomLeft()
    {
        var transform = Parse(
            """{"originPosition":"lowerLeft","tolerance":2,"extent":{"xmin":10,"ymin":20,"xmax":110,"ymax":120}}""");

        transform.OriginPosition.Should().Be(QuantizationTransform.LowerLeft);
        transform.TranslateY.Should().Be(20); // ymin for lowerLeft
    }

    [UnitTest]
    public void Parse_MissingExtent_ReturnsError()
    {
        var result = FeatureQuantizer.Parse("""{"tolerance":1}""");
        result.Transform.Should().BeNull();
        result.Error.Should().Contain("extent");
    }

    [UnitTest]
    public void Parse_OmittedToleranceWithMaxAllowableOffset_UsesMaxAllowableOffset()
    {
        var result = FeatureQuantizer.Parse(
            """{"originPosition":"upperLeft","extent":{"xmin":0,"ymin":0,"xmax":1000,"ymax":2000}}""",
            maxAllowableOffset: 2.5);

        result.Error.Should().BeNull();
        result.Transform.Should().NotBeNull();
        result.Transform!.ScaleX.Should().Be(2.5);
        result.Transform.ScaleY.Should().Be(2.5);
    }

    [UnitTest]
    public void Parse_OmittedToleranceWithoutMaxAllowableOffset_UsesTenThousandGridDefault()
    {
        var result = FeatureQuantizer.Parse(
            """{"originPosition":"upperLeft","extent":{"xmin":0,"ymin":0,"xmax":1000,"ymax":2000}}""");

        result.Error.Should().BeNull();
        result.Transform.Should().NotBeNull();
        result.Transform!.ScaleX.Should().BeApproximately(0.1, 1e-12);
        result.Transform.ScaleY.Should().BeApproximately(0.2, 1e-12);
    }

    [UnitTest]
    public void Parse_NonPositiveTolerance_ReturnsError()
    {
        var result = FeatureQuantizer.Parse(
            """{"tolerance":0,"extent":{"xmin":0,"ymin":0,"xmax":1,"ymax":1}}""");
        result.Transform.Should().BeNull();
        result.Error.Should().Contain("tolerance");
    }

    [UnitTest]
    public void Parse_EditMode_ReturnsError()
    {
        var result = FeatureQuantizer.Parse(
            """{"mode":"edit","tolerance":1,"extent":{"xmin":0,"ymin":0,"xmax":1,"ymax":1}}""");
        result.Transform.Should().BeNull();
        result.Error.Should().Contain("mode");
    }

    [UnitTest]
    public void Parse_Malformed_ReturnsError()
    {
        var result = FeatureQuantizer.Parse("not json");
        result.Transform.Should().BeNull();
        result.Error.Should().NotBeNull();
    }

    [UnitTest]
    public void Quantize_Point_MapsToIntegerGrid()
    {
        var transform = Parse(
            """{"tolerance":2,"extent":{"xmin":0,"ymin":0,"xmax":100,"ymax":100}}""");

        var quantized = FeatureQuantizer.Quantize(new GeoServicesGeometry { X = 10, Y = 90 }, transform);

        quantized.X.Should().Be(5); // (10-0)/2
        quantized.Y.Should().Be(5); // (100-90)/2 upperLeft
    }

    [UnitTest]
    public void Quantize_Ring_DeltaEncodesFirstAbsoluteThenDeltas()
    {
        var transform = Parse(UpperLeftJson);
        var geometry = new GeoServicesGeometry
        {
            Rings =
            [
                [[10, 90], [20, 90], [20, 80], [10, 90]],
            ],
        };

        var quantized = FeatureQuantizer.Quantize(geometry, transform);

        var ring = quantized.Rings![0];
        ring[0].Should().Equal(10, 10);   // absolute: (10-0)/1, (100-90)/1
        ring[1].Should().Equal(10, 0);    // delta to (20,90)
        ring[2].Should().Equal(0, 10);    // delta to (20,80)
        ring[3].Should().Equal(-10, -10); // delta back to (10,90)
    }

    [UnitTest]
    public void Quantize_Ring_RoundTripsWithinTolerance()
    {
        var transform = Parse(
            """{"tolerance":0.5,"extent":{"xmin":-122.7,"ymin":37.3,"xmax":-121.9,"ymax":37.8}}""");
        double[][] originalRing =
        [
            [-122.6, 37.7], [-122.0, 37.75], [-122.1, 37.4], [-122.6, 37.7],
        ];
        var geometry = new GeoServicesGeometry { Rings = [originalRing] };

        var quantized = FeatureQuantizer.Quantize(geometry, transform);
        var decoded = Dequantize(quantized.Rings![0], transform);

        for (var i = 0; i < originalRing.Length; i++)
        {
            decoded[i][0].Should().BeApproximately(originalRing[i][0], transform.ScaleX);
            decoded[i][1].Should().BeApproximately(originalRing[i][1], transform.ScaleY);
        }
    }

    [UnitTest]
    public void Quantize_HoleSmallerThanTolerance_ReturnsOnlyTheShellWithoutRepeatedVertices()
    {
        var transform = Parse("""{"tolerance":10,"extent":{"xmin":0,"ymin":0,"xmax":100,"ymax":100}}""");
        var geometry = new GeoServicesGeometry
        {
            Rings =
            [
                [[0, 100], [3, 100], [100, 100], [100, 0], [0, 0], [0, 100]],
                [[50, 50], [50, 51], [51, 51], [51, 50], [50, 50]],
            ],
        };

        var quantized = FeatureQuantizer.Quantize(geometry, transform);

        var shell = quantized.Rings.Should().ContainSingle().Subject;
        shell.Should().HaveCount(5);
        shell.Skip(1).Should().NotContain(delta => delta[0] == 0 && delta[1] == 0);
    }

    [UnitTest]
    public void Quantize_PathWithRepeatedGridPoints_KeepsEveryVertex()
    {
        var transform = Parse("""{"tolerance":10,"extent":{"xmin":0,"ymin":0,"xmax":100,"ymax":100}}""");
        var geometry = new GeoServicesGeometry { Paths = [[[0, 0], [1, 1], [50, 50]]] };

        var quantized = FeatureQuantizer.Quantize(geometry, transform);

        quantized.Paths![0].Should().HaveCount(3);
    }

    [UnitTest]
    public void Quantize_EnvelopeAndNull_PassThroughUnchanged()
    {
        var transform = Parse(UpperLeftJson);
        var envelope = new GeoServicesGeometry { Xmin = 0, Ymin = 0, Xmax = 10, Ymax = 10 };

        var quantized = FeatureQuantizer.Quantize(envelope, transform);

        quantized.Xmin.Should().Be(0);
        quantized.Xmax.Should().Be(10);
        quantized.Rings.Should().BeNull();
    }

    // Reconstructs world coordinates from a delta-encoded quantized ring.
    private static double[][] Dequantize(double[][] ring, QuantizationTransform transform)
    {
        var decoded = new double[ring.Length][];
        long qx = 0;
        long qy = 0;
        for (var i = 0; i < ring.Length; i++)
        {
            qx = i == 0 ? (long)ring[i][0] : qx + (long)ring[i][0];
            qy = i == 0 ? (long)ring[i][1] : qy + (long)ring[i][1];
            var worldX = transform.TranslateX + (qx * transform.ScaleX);
            var worldY = transform.OriginPosition == QuantizationTransform.LowerLeft
                ? transform.TranslateY + (qy * transform.ScaleY)
                : transform.TranslateY - (qy * transform.ScaleY);
            decoded[i] = [worldX, worldY];
        }

        return decoded;
    }
}

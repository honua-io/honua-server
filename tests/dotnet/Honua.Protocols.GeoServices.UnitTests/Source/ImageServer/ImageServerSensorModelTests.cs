// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public class ImageServerSensorModelTests
{
    [UnitTest]
    public void TryReadOffNadirAngle_WithCamelCaseField_ReturnsAngle()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"offNadirAngle": 12.5}""",
        };

        ImageServerSensorModel.TryReadOffNadirAngle(metadata).Should().Be(12.5);
    }

    [UnitTest]
    public void TryReadOffNadirAngle_WithSnakeCaseField_NormalisesSign()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"off_nadir_angle": -7}""",
        };

        ImageServerSensorModel.TryReadOffNadirAngle(metadata).Should().Be(7);
    }

    [UnitTest]
    public void TryReadOffNadirAngle_WithNoMetadata_ReturnsNull()
    {
        ImageServerSensorModel.TryReadOffNadirAngle(null).Should().BeNull();
    }

    [UnitTest]
    public void TryReadOffNadirAngle_WithMalformedJson_ReturnsNull()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = "{not-json",
        };

        ImageServerSensorModel.TryReadOffNadirAngle(metadata).Should().BeNull();
    }

    [UnitTest]
    public void TryReadRpc_WithOffsetScaleTerms_BuildsRoundTrippableModel()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = """
            {
                "sampleOffset": 1000, "lineOffset": 800,
                "longOffset": -120.0, "latOffset": 35.0,
                "sampleScale": 1000, "lineScale": 800,
                "longScale": 0.05, "latScale": 0.04
            }
            """,
        };

        var rpc = ImageServerSensorModel.TryReadRpc(metadata);
        rpc.Should().NotBeNull();
        var rpcValue = rpc!.Value;

        // The sample/line centre maps to the ground centre (offsets), and round-trips.
        var (lon, lat) = rpcValue.ImageToGround(1000, 800);
        lon.Should().BeApproximately(-120.0, 1e-9);
        lat.Should().BeApproximately(35.0, 1e-9);

        var (sample, line) = rpcValue.GroundToImage(lon, lat);
        sample.Should().BeApproximately(1000, 1e-6);
        line.Should().BeApproximately(800, 1e-6);

        // A one-scale offset in sample maps to a one-longitude-scale offset in ground.
        var (lon2, _) = rpcValue.ImageToGround(2000, 800);
        lon2.Should().BeApproximately(-120.0 + 0.05, 1e-9);
    }

    [UnitTest]
    public void TryReadRpc_WithZeroScale_ReturnsNullToAvoidDegenerateTransform()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = """
            {
                "sampleOffset": 0, "lineOffset": 0, "longOffset": 0, "latOffset": 0,
                "sampleScale": 0, "lineScale": 1, "longScale": 1, "latScale": 1
            }
            """,
        };

        ImageServerSensorModel.TryReadRpc(metadata).Should().BeNull();
    }

    [UnitTest]
    public void TryReadRpc_WithAbbreviatedScaleAliases_BuildsModel()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = """
            {
                "sampleOffset": 1000, "lineOffset": 800,
                "longOffset": -120.0, "latOffset": 35.0,
                "sampScale": 1000, "lineScl": 800,
                "longScl": 0.05, "latScl": 0.04
            }
            """,
        };

        var rpc = ImageServerSensorModel.TryReadRpc(metadata);

        var rpcValue = rpc ?? throw new InvalidOperationException("Expected RPC metadata.");
        rpcValue.LineScale.Should().Be(800);
        rpcValue.LongitudeScale.Should().Be(0.05);
        rpcValue.LatitudeScale.Should().Be(0.04);
    }

    [UnitTest]
    public void TryReadRpc_WithNoMetadata_ReturnsNull()
    {
        ImageServerSensorModel.TryReadRpc(null).Should().BeNull();
        ImageServerSensorModel.TryReadRpc(new RasterSensorMetadata { RasterDataId = 1 }).Should().BeNull();
    }

    [UnitTest]
    public void ReadControlPoints_WithPairedPoints_ParsesImageAndReferenceCoordinates()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """
            {
              "controlPoints": [
                { "imagePoint": { "x": 512.0, "y": 384.0 },
                  "referencePoint": { "x": -117.161, "y": 32.716, "z": 104.2, "spatialReference": { "wkid": 4326 } } },
                { "sourcePoint": { "x": 1024.0, "y": 768.0 },
                  "targetPoint": { "x": -117.155, "y": 32.720 } }
              ]
            }
            """,
        };

        var points = ImageServerSensorModel.ReadControlPoints(metadata, defaultReferenceSrid: 3857);

        points.Should().HaveCount(2);

        points[0].ImageX.Should().Be(512.0);
        points[0].ImageY.Should().Be(384.0);
        points[0].ReferenceX.Should().Be(-117.161);
        points[0].ReferenceY.Should().Be(32.716);
        points[0].ReferenceZ.Should().Be(104.2);
        points[0].ReferenceSrid.Should().Be(4326);

        // sourcePoint/targetPoint aliases parse; missing SR falls back to the default (raster) SRID.
        points[1].ImageX.Should().Be(1024.0);
        points[1].ReferenceZ.Should().BeNull();
        points[1].ReferenceSrid.Should().Be(3857);
    }

    [UnitTest]
    public void ReadControlPoints_WithTiePointsAndGcpsAliases_ParsesArray()
    {
        var tiePoints = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """
            { "tiePoints": [ { "imagePoint": { "x": 1, "y": 2 }, "referencePoint": { "x": 3, "y": 4 } } ] }
            """,
        };
        var gcps = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """
            { "gcps": [ { "imagePoint": { "x": 1, "y": 2 }, "referencePoint": { "x": 3, "y": 4 } } ] }
            """,
        };

        ImageServerSensorModel.ReadControlPoints(tiePoints).Should().HaveCount(1);
        ImageServerSensorModel.ReadControlPoints(gcps).Should().HaveCount(1);
    }

    [UnitTest]
    public void ReadControlPoints_SkipsEntriesMissingEitherPointOrCoordinates()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """
            {
              "controlPoints": [
                { "imagePoint": { "x": 1, "y": 2 } },
                { "referencePoint": { "x": 3, "y": 4 } },
                { "imagePoint": { "x": 5 }, "referencePoint": { "x": 6, "y": 7 } },
                { "imagePoint": { "x": 8, "y": 9 }, "referencePoint": { "x": 10, "y": 11 } }
              ]
            }
            """,
        };

        var points = ImageServerSensorModel.ReadControlPoints(metadata);
        points.Should().HaveCount(1);
        points[0].ImageX.Should().Be(8);
    }

    [UnitTest]
    public void TryReadSunGeometry_WithCamelCaseElevationAndAzimuth_ReturnsBoth()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"sunElevation": 45.0, "sunAzimuth": 137.5}""",
        };

        var sun = ImageServerSensorModel.TryReadSunGeometry(metadata);
        var sunValue = sun ?? throw new InvalidOperationException("Expected sun geometry.");
        sunValue.SunElevationDegrees.Should().Be(45.0);
        sunValue.SunAzimuthDegrees.Should().Be(137.5);
    }

    [UnitTest]
    public void TryReadSunGeometry_WithSnakeCaseElevation_ParsesWithoutAzimuth()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"sun_elevation": 62.0}""",
        };

        var sun = ImageServerSensorModel.TryReadSunGeometry(metadata);
        var sunValue = sun ?? throw new InvalidOperationException("Expected sun geometry.");
        sunValue.SunElevationDegrees.Should().Be(62.0);
        sunValue.SunAzimuthDegrees.Should().BeNull();
    }

    [UnitTest]
    public void TryReadSunGeometry_WithSolarElevationAlias_Parses()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"solarElevation": 30.0, "solarAzimuth": 200.0}""",
        };

        var sun = ImageServerSensorModel.TryReadSunGeometry(metadata);
        var sunValue = sun ?? throw new InvalidOperationException("Expected sun geometry.");
        sunValue.SunElevationDegrees.Should().Be(30.0);
        sunValue.SunAzimuthDegrees.Should().Be(200.0);
    }

    [UnitTest]
    public void TryReadSunGeometry_WithIlluminationVector_DerivesElevationAndAzimuth()
    {
        // Vector (1, 0, 1): |v| = sqrt(2), elevation = asin(1/sqrt(2)) = 45°, azimuth = atan2(1, 0) = 90°.
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"sunDirection": {"x": 1.0, "y": 0.0, "z": 1.0}}""",
        };

        var sun = ImageServerSensorModel.TryReadSunGeometry(metadata);
        var sunValue = sun ?? throw new InvalidOperationException("Expected sun geometry.");
        sunValue.SunElevationDegrees.Should().BeApproximately(45.0, 1e-9);
        sunValue.SunAzimuthDegrees.Should().BeApproximately(90.0, 1e-9);
    }

    [UnitTest]
    public void TryReadSunGeometry_WithOutOfRangeElevation_ReturnsNull()
    {
        // 0° and 90° make the shadow-height tangent degenerate; out-of-range angles are not honest.
        ImageServerSensorModel.TryReadSunGeometry(new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"sunElevation": 0.0}""",
        }).Should().BeNull();
        ImageServerSensorModel.TryReadSunGeometry(new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"sunElevation": 90.0}""",
        }).Should().BeNull();
        ImageServerSensorModel.TryReadSunGeometry(new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"sunElevation": 120.0}""",
        }).Should().BeNull();
    }

    [UnitTest]
    public void TryReadSunGeometry_WithNoMetadataOrSunGeometry_ReturnsNull()
    {
        ImageServerSensorModel.TryReadSunGeometry(null).Should().BeNull();
        ImageServerSensorModel.TryReadSunGeometry(new RasterSensorMetadata { RasterDataId = 1 }).Should().BeNull();
        ImageServerSensorModel.TryReadSunGeometry(new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"offNadirAngle": 5}""",
        }).Should().BeNull();
        ImageServerSensorModel.TryReadSunGeometry(new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = "{not-json",
        }).Should().BeNull();
    }

    [UnitTest]
    public void ReadControlPoints_WithNoMetadataOrControlPoints_ReturnsEmpty()
    {
        ImageServerSensorModel.ReadControlPoints(null).Should().BeEmpty();
        ImageServerSensorModel.ReadControlPoints(new RasterSensorMetadata { RasterDataId = 1 }).Should().BeEmpty();
        ImageServerSensorModel.ReadControlPoints(new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = """{"offNadirAngle": 5}""",
        }).Should().BeEmpty();
        ImageServerSensorModel.ReadControlPoints(new RasterSensorMetadata
        {
            RasterDataId = 1,
            ExteriorOrientationJson = "{not-json",
        }).Should().BeEmpty();
    }

    [UnitTest]
    public void TryReadRpc_With20TermPolynomialCoefficients_EvaluatesAndInvertsCubicRpc00B()
    {
        // North-up RPC00B model with non-linear quadratic/cubic terms and negative line scale
        // (+dLat -> -line, c[2] = -1.0 in lineNumCoeff) plus height sensitivity.
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = """
            {
                "sampleOffset": 1000, "lineOffset": 800,
                "longOffset": -120.0, "latOffset": 35.0,
                "heightOffset": 100.0,
                "sampleScale": 1000, "lineScale": 800,
                "longScale": 0.05, "latScale": 0.04,
                "heightScale": 500.0,
                "sampNumCoeff": [0.01, 1.0, 0.02, 0.005, 0.01, 0, 0, 0.004, 0.002, 0, 0, 0.001, 0, 0, 0, 0, 0, 0, 0, 0],
                "sampDenCoeff": [1.0, 0.002, 0.001, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
                "lineNumCoeff": [-0.005, -0.015, -1.0, 0.008, 0.006, 0, 0, 0.002, -0.003, 0, 0, 0, 0, 0, 0, -0.001, 0, 0, 0, 0],
                "lineDenCoeff": [1.0, -0.001, 0.002, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
            }
            """,
        };

        var rpc = ImageServerSensorModel.TryReadRpc(metadata);
        rpc.Should().NotBeNull();
        var model = rpc!.Value;
        model.HasPolynomialCoefficients.Should().BeTrue();

        const double testLon = -119.985;
        const double testLat = 35.012;
        const double testHeight = 250.0;

        var (sample, line) = model.GroundToImage(testLon, testLat, testHeight);
        // Because latitude is north of latOffset (+0.012) and lineNumCoeff[2] = -1.0,
        // line must be less than lineOffset (800).
        line.Should().BeLessThan(800d);
        sample.Should().BeGreaterThan(1000d);

        var (recoveredLon, recoveredLat) = model.ImageToGround(sample, line, testHeight);
        recoveredLon.Should().BeApproximately(testLon, 1e-9);
        recoveredLat.Should().BeApproximately(testLat, 1e-9);
    }

    [UnitTest]
    public void TryReadRpc_WithOffsetScaleTerms_MapsNorthUpCornerCorrectly()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = """
            {
                "sampleOffset": 1000, "lineOffset": 800,
                "longOffset": -120.0, "latOffset": 35.0,
                "sampleScale": 1000, "lineScale": 800,
                "longScale": 0.05, "latScale": 0.04
            }
            """,
        };

        var model = ImageServerSensorModel.TryReadRpc(metadata)
            ?? throw new InvalidOperationException("Expected RPC metadata.");

        var (lon, lat) = model.ImageToGround(1000, 0);
        lon.Should().BeApproximately(-120.0, 1e-9);
        lat.Should().BeApproximately(35.04, 1e-9);

        var (sample, line) = model.GroundToImage(lon, lat);
        sample.Should().BeApproximately(1000, 1e-6);
        line.Should().BeApproximately(0, 1e-6);
    }

    [UnitTheory]
    [InlineData("""
        {
            "sampleOffset": 1000, "lineOffset": 800, "longOffset": -120.0, "latOffset": 35.0,
            "sampleScale": 1000, "lineScale": 800, "longScale": 0.05, "latScale": 0.04,
            "sampNumCoeff": [0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
            "sampDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
            "lineNumCoeff": [0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
            "lineDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]
        }
        """)]
    [InlineData("""
        {
            "sampleOffset": 1000, "lineOffset": 800, "longOffset": -120.0, "latOffset": 35.0,
            "sampleScale": 1000, "lineScale": 800, "longScale": 0.05, "latScale": 0.04,
            "sampNumCoeff": [0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
            "sampDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
            "lineNumCoeff": [0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]
        }
        """)]
    public void TryReadRpc_WithMalformedOrPartialCoefficientArrays_ReturnsNull(string rpcJson)
    {
        var metadata = new RasterSensorMetadata { RasterDataId = 1, RpcJson = rpcJson };
        ImageServerSensorModel.TryReadRpc(metadata).Should().BeNull();
    }

    public static TheoryData<string, double, double> UnconvergedOrSingularRpcCases => new()
    {
        {
            """
            {
                "sampleOffset": 0, "lineOffset": 0, "longOffset": 0, "latOffset": 0,
                "sampleScale": 1, "lineScale": 1, "longScale": 1, "latScale": 1,
                "sampNumCoeff": [0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "sampDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineNumCoeff": [0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]
            }
            """,
            10d,
            10d
        },
        {
            """
            {
                "sampleOffset": 0, "lineOffset": 0, "longOffset": 0, "latOffset": 0,
                "sampleScale": 1, "lineScale": 1, "longScale": 1, "latScale": 1,
                "sampNumCoeff": [0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "sampDenCoeff": [0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineNumCoeff": [0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]
            }
            """,
            0.5d,
            0.5d
        },
        {
            """
            {
                "sampleOffset": 0, "lineOffset": 0, "longOffset": 0, "latOffset": 0,
                "sampleScale": 1, "lineScale": 1, "longScale": 1, "latScale": 1,
                "sampNumCoeff": [0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "sampDenCoeff": [1,0,0,0,0,0,0,1,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineNumCoeff": [0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]
            }
            """,
            10d,
            0d
        },
        {
            """
            {
                "sampleOffset": 0, "lineOffset": 0, "longOffset": 0, "latOffset": 0,
                "sampleScale": 1, "lineScale": 1, "longScale": 1, "latScale": 1,
                "sampNumCoeff": [0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "sampDenCoeff": [1,0,0,0,0,0,0,1,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineNumCoeff": [0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]
            }
            """,
            0.55d,
            0d
        },
    };

    [UnitTheory]
    [MemberData(nameof(UnconvergedOrSingularRpcCases))]
    public void TryImageToGround_SingularZeroDenominatorOrNonConvergent_ReturnsNull(
        string rpcJson,
        double sample,
        double line)
    {
        var model = ImageServerSensorModel.TryReadRpc(new RasterSensorMetadata { RasterDataId = 1, RpcJson = rpcJson })
            ?? throw new InvalidOperationException("Expected RPC metadata.");

        model.TryImageToGround(sample, line).Should().BeNull();
    }

    [UnitTest]
    public void TryGroundToImage_ZeroRationalDenominator_ReturnsNull()
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = """
            {
                "sampleOffset": 0, "lineOffset": 0, "longOffset": 0, "latOffset": 0,
                "sampleScale": 1, "lineScale": 1, "longScale": 1, "latScale": 1,
                "sampNumCoeff": [0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "sampDenCoeff": [0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineNumCoeff": [0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
                "lineDenCoeff": [1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]
            }
            """,
        };

        var model = ImageServerSensorModel.TryReadRpc(metadata)
            ?? throw new InvalidOperationException("Expected RPC metadata.");

        model.TryGroundToImage(0.5, 0.5).Should().BeNull();
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed partial class OgcFeaturesGeometryServicesTests
{
    [UnitTheory]
    [InlineData("POLYGON ((10 20,10 30,15 30,15 20,10 20),(11 21,13 21,13 23,11 23,11 21))")]
    [InlineData("MULTIPOLYGON (((0 0,3 0,3 2,0 0)),((8 5,9 6,9 5,8 5)))")]
    [InlineData("LINESTRING (-0 -1,1.125 -3.375,2E-9 9.5E-6,-1.25E+20 -1E16)")]
    [InlineData("MULTILINESTRING ((1 2,3 4),(5 6,7 8,9 10))")]
    [InlineData("MULTIPOINT ((0 0),(10 10))")]
    [InlineData("GEOMETRYCOLLECTION (LINESTRING (1 1,2 3),POINT (5 7))")]
    [InlineData("POLYGON EMPTY")]
    [InlineData("LINESTRING EMPTY")]
    [InlineData("MULTILINESTRING (EMPTY,(1 2,3 4))")]
    [InlineData("MULTIPOLYGON EMPTY")]
    [InlineData("LINESTRING ZM (1 2 3 4,5 6 7 8)")]
    [InlineData("POLYGON Z ((1 1 2,3 1 4,3 2 5,1 1 2))")]
    [InlineData("LINESTRING M (1 2 3,4 5 6)")]
    public void WriteGeometry_ProjectedShapes_PreservesMaterializedGeoJsonBytes(string wkt)
    {
        var shape = new WKTReader().Read(wkt);
        foreach (var order in new[] { AxisOrder.EastNorth, AxisOrder.NorthEast })
        {
            foreach (var precision in new[] { -1, 2 })
            {
                var wkb = new WKBWriter(order == AxisOrder.EastNorth ? ByteOrder.BigEndian : ByteOrder.LittleEndian,
                    true, wkt.Contains(" Z", StringComparison.Ordinal), wkt.Contains("M ", StringComparison.Ordinal)).Write(shape);
                VerifyShape(wkb, order, new GeometryLimits { MaxCoordinatePrecision = precision });
            }
        }
    }

    [UnitTheory]
    [InlineData("POLYGON ((10 20,10 30,15 30,15 20,10 20),(11 21,13 21,13 23,11 23,11 21))")]
    [InlineData("POLYGON ((0 0,10 0,10 10,0 10,0 0),(1 1,3 1,2 3,1 1),(5 1,6 3.001,7 3.002,8 1,5 1))")]
    [InlineData("POLYGON ((0 0,10 0,10 10,0 10,0 0),(1 1,2 3,3 2,4 3,5 1,1 1))")]
    [InlineData("POLYGON ((-0 0,1.125 -3.375,2.125000005 1.005,0 0))")]
    [InlineData("POLYGON ((0.001 0.001,0.001 0.003,0.003 0.003,0.001 0.001))")]
    [InlineData("POLYGON ((1 1,2 2,3 3,1 1))")]
    [InlineData("POLYGON ((1 3,2 2,3 1,1 3))")]
    [InlineData("POLYGON ((0 0,2 2.001,2 2.001,3 2.002,4 0,0 0))")]
    [InlineData("POLYGON ((0 0,2 3,3 1,4 3,5 0,0 0))")]
    [InlineData("POLYGON ((0 0,1 0,2 1,3 1.001,3 1,4 1,0 0))")]
    [InlineData("POLYGON EMPTY")]
    [InlineData("LINESTRING (-0 1,1.125 2.125,3 4)")]
    [InlineData("MULTILINESTRING ((1 2,3 4),(5 6,7 8,9 10))")]
    [InlineData("MULTIPOLYGON (((0 0,3 0,3 2,0 0)),((8 5,9 6,9 5,8 5)))")]
    [InlineData("MULTILINESTRING (EMPTY,(1 2,3 4))")]
    [InlineData("LINESTRING (-0 0,0 -1,1000000 20000000,-9999999999999 9999999999999,10000000000000 -10000000000000)")]
    [InlineData("LINESTRING (-0.0001 0.00010001,0.001 -0.01230,0.99999999 -0.99999999,1.00000001 1.10000001)")]
    [InlineData("LINESTRING (-987654.87654321 -100000.00000001,-0.12345678 0.5)")]
    public void WriteGeometry_PlainShapes_PreserveMaterializedGeoJsonBytes(string wkt)
    {
        var shape = new WKTReader().Read(wkt);
        foreach (var endian in new[] { ByteOrder.BigEndian, ByteOrder.LittleEndian })
        {
            var wkb = new WKBWriter(endian, handleSRID: false).Write(shape);
            foreach (var order in new[] { AxisOrder.EastNorth, AxisOrder.NorthEast })
            {
                foreach (var precision in new[] { -1, 2, 8 })
                {
                    VerifyShape(wkb, order, new GeometryLimits { MaxCoordinatePrecision = precision });
                }
            }
        }
    }

    [UnitTheory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    public void WriteGeometry_FractionalOrdinates_PreserveMaterializedGeoJsonBytes(int precision)
    {
        var coordinates = new List<Coordinate>();
        foreach (var value in new[] { 0.0, 1e-8, 1e-4, 0.00010001, 0.00125, 0.125, 21.75, 157.12345678, 999999.99999999, 1e6 })
        {
            coordinates.Add(new Coordinate(value, -value));
            coordinates.Add(new Coordinate(Math.BitDecrement(value), Math.BitIncrement(value)));
            coordinates.Add(new Coordinate(Math.BitDecrement(-value), Math.BitIncrement(-value)));
        }

        var random = new Random(53);
        for (var i = 0; i < 512; i++)
        {
            var value = (random.NextDouble() - 0.5) * (i % 2 == 0 ? 360 : 2e6);
            coordinates.Add(new Coordinate(Math.Round(value, i % 9), value));
        }

        var wkb = new WKBWriter().Write(new LineString(coordinates.ToArray()));
        VerifyShape(wkb, AxisOrder.EastNorth, new GeometryLimits { MaxCoordinatePrecision = precision });
    }

    [UnitTest]
    public void WriteGeometry_PlainMultiLineWithMeasuredChild_PreservesMaterializedGeoJsonBytes()
    {
        var line = new WKTReader().Read("LINESTRING ZM (1 2 3 4,5 6 7 8)");
        var child = new WKBWriter(ByteOrder.BigEndian, false, true, true).Write(line);
        byte[] wkb = [1, 5, 0, 0, 0, 1, 0, 0, 0, .. child];
        VerifyShape(wkb, AxisOrder.EastNorth, new GeometryLimits());
        VerifyShape(wkb, AxisOrder.NorthEast, new GeometryLimits());
    }

    [UnitTheory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void WriteGeometry_NonFinitePosition_PreservesMaterializedGeoJsonBytes(double ordinate)
    {
        foreach (var shape in new Geometry[]
        {
            new LineString([new Coordinate(1, 2), new Coordinate(ordinate, 4), new Coordinate(5, 6)]),
            new LineString([new Coordinate(1, 2), new Coordinate(3, ordinate)]),
            new Polygon(new LinearRing([new Coordinate(1, 1), new Coordinate(1, 2), new Coordinate(ordinate, 2), new Coordinate(1, 1)]))
        })
        {
            var wkb = new WKBWriter().Write(shape);
            VerifyShape(wkb, AxisOrder.EastNorth, new GeometryLimits());
            VerifyShape(wkb, AxisOrder.NorthEast, new GeometryLimits());
        }
    }

    [UnitTest]
    public void WriteGeometry_RotatedShellWithRoundedPeak_PreservesMaterializedGeoJsonBytes()
    {
        var points = new WKTReader().Read("POLYGON ((0 0,2 0,3 2.001,2 2.002,1 1,0 0))").Coordinates[..^1];
        for (var i = 0; i < points.Length; i++)
        {
            Coordinate[] shell = [.. points[i..], .. points[..i], points[i]];
            for (var direction = 0; direction < 2; direction++)
            {
                var wkb = new WKBWriter().Write(new Polygon(new LinearRing(shell)));
                VerifyShape(wkb, AxisOrder.NorthEast, new GeometryLimits { MaxCoordinatePrecision = 2 });
                VerifyShape(wkb, AxisOrder.EastNorth, new GeometryLimits { MaxCoordinatePrecision = 8 });
                Array.Reverse(shell);
            }
        }
    }

    [UnitTest]
    public void WriteGeometry_PlainLineWithTrailingPosition_RespectsDeclaredCount()
    {
        var wkb = new WKBWriter().Write(new WKTReader().Read("LINESTRING (1 2,3 4,5 6)"));
        wkb[5] = 2;
        VerifyShape(wkb, AxisOrder.NorthEast, new GeometryLimits());
    }

    [UnitTheory]
    [InlineData("LINESTRING (1 2,3 4,5 6)", 1)]
    [InlineData("POLYGON ((0 0,2 0,1 2,0 0))", 1)]
    [InlineData("POLYGON ((0 0,10 0,10 10,0 10,0 0),(1 1,3 1,2 3,1 1))", 16)]
    public void WriteGeometry_TruncatedPosition_FailsBeforeWriting(string wkt, int missingBytes)
    {
        var members = CreateMembers(CreateSut(), AxisOrder.EastNorth);
        var wkb = new WKBWriter().Write(new WKTReader().Read(wkt))[..^missingBytes];
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);

        Action write = () => members.WriteGeometry(writer, wkb);

        write.Should().Throw<ParseException>();
        (writer.BytesCommitted + writer.BytesPending).Should().Be(0);
    }

    [UnitTest]
    public void WriteGeometry_WholeOrdinates_PreserveSignSuffixAndPrecision()
    {
        var line = new LineString(
        [
            new Coordinate(-0d, -0d),
            new Coordinate(0d, 1.25),
            new Coordinate(-9_999_999_999_999, -9_999_999_999_999),
            new Coordinate(10_000_000_000_000, -10_000_000_000_000),
            new Coordinate(1.125, 20_000_000),
            new Coordinate(179.99999999, -0.00000001)
        ]);
        var wkb = new WKBWriter().Write(line);
        VerifyShape(wkb, AxisOrder.EastNorth, new GeometryLimits { MaxCoordinatePrecision = -1 });
        VerifyShape(wkb, AxisOrder.NorthEast, new GeometryLimits { MaxCoordinatePrecision = 0 });
    }

    [UnitTest]
    public void WriteGeometry_FiniteExtremes_PreservesMaterializedGeoJsonBytes()
    {
        var line = new LineString(
        [
            new Coordinate(double.Epsilon, double.MaxValue),
            new Coordinate(Math.BitDecrement(1e17), -1e17),
            new Coordinate(double.MinValue, -double.Epsilon),
            new Coordinate(1e17, -0.0)
        ]);
        VerifyShape(new WKBWriter().Write(line), AxisOrder.EastNorth, new GeometryLimits { MaxCoordinatePrecision = -1 });
    }

    [UnitTest]
    public void WriteGeometry_SimplificationBeforeProjection_PreservesMaterializedGeoJsonBytes()
    {
        var line = new WKTReader().Read("LINESTRING (1 1,2 1.000001,3 1,4 1,5 2)");
        line.SRID = 3857;
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true).Write(line);
        var limits = new GeometryLimits { MaxVerticesPerGeometry = 3, SimplifyTolerance = 0.01 };
        var service = CreateSut(new LimitsOptions { Geometry = limits });
        var simplified = service.ConvertWkbToSimpleGeometry(wkb, AxisOrder.NorthEast);
        using var coordinates = JsonDocument.Parse(simplified!.CoordinatesJson!);
        coordinates.RootElement.GetArrayLength().Should().Be(3);
        VerifyShape(wkb, AxisOrder.NorthEast, limits);
    }

    private static void VerifyShape(byte[] wkb, AxisOrder order, GeometryLimits limits)
    {
        var service = CreateSut(new LimitsOptions { Geometry = limits });
        var members = CreateMembers(service, order);
        var expected = service.ConvertWkbToSimpleGeometry(wkb, order);
        var actual = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(actual);
        members.WriteGeometry(writer, wkb);
        writer.Flush();
        actual.WrittenSpan.ToArray().Should().Equal(JsonSerializer.SerializeToUtf8Bytes(expected!, members.GeometryType));
    }

    private static OgcGeoJsonMemberWriter CreateMembers(OgcFeaturesGeometryServices service, AxisOrder order)
        => new()
        {
            AxisOrder = order,
            GeometryServices = service,
            GeometryType = OgcJsonContext.Default.SimpleGeoJsonGeometry,
            ValueType = OgcJsonContext.Default.Object
        };

    [UnitTest]
    public void WriteGeometry_PositionArray_RespectsWriterDepthLimit()
    {
        var members = CreateMembers(CreateSut(), AxisOrder.EastNorth);
        var wkb = new WKBWriter().Write(new WKTReader().Read("LINESTRING (1.125 2.75,-0.25 36.5)"));
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = 2 });

        Action write = () => members.WriteGeometry(writer, wkb);

        write.Should().Throw<InvalidOperationException>();
    }

    [UnitTest]
    public void WriteGeometry_IndentedWriter_IndentsPositionArrays()
    {
        var members = CreateMembers(CreateSut(), AxisOrder.NorthEast);
        var wkb = new WKBWriter().Write(new WKTReader().Read("LINESTRING (1.125 2.75,-0.25 36.5)"));
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true });

        members.WriteGeometry(writer, wkb);
        writer.Flush();

        System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan).Should().Contain("\n    [");
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        document.RootElement.GetProperty("coordinates")[0][0].GetDouble().Should().Be(2.75);
    }
}

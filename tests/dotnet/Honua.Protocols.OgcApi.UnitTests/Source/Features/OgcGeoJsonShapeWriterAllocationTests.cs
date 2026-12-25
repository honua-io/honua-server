// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed partial class OgcFeaturesGeometryServicesTests
{
    [UnitTest]
    public void WriteGeometry_AscendingRing_AvoidsAllocatingCoordinatesAtEachNewHighPoint()
    {
        var shell = Enumerable.Range(0, 270).Select(i => new Coordinate(i, i * i)).ToList();
        shell.Add(shell[0].Copy());
        var bytes = MeasureGeometryAllocations(new Polygon(new LinearRing(shell.ToArray())));
        bytes.Should().BeLessThan(1_024, "a ring with a unique peak needs only its two neighbours for winding");
    }

    public enum PolygonWinding
    {
        CounterClockwise,
        Clockwise
    }

    [UnitTheory]
    [InlineData(PolygonWinding.CounterClockwise)]
    [InlineData(PolygonWinding.Clockwise)]
    public void WriteGeometry_PlainPolygon_AvoidsPerVertexObjects(PolygonWinding winding)
    {
        var bytes = MeasureGeometryAllocations(new Polygon(new LinearRing(CreatePolygonShell(winding))));
        bytes.Should().BeLessThan(1_024, "ordinary polygon rings should use packed XY coordinates");
    }

    [UnitTest]
    public void WriteGeometry_PolygonWithHole_AvoidsPerVertexObjects()
    {
        var shell = new LinearRing(CreatePolygonShell(PolygonWinding.Clockwise));
        var hole = new LinearRing(CreatePolygonShell(PolygonWinding.CounterClockwise, radius: 0.5));
        MeasureGeometryAllocations(new Polygon(shell, [hole])).Should().BeLessThan(2_048);
    }

    [UnitTest]
    public void WriteGeometry_PlainLine_AvoidsCopyingTheCoordinateBuffer()
    {
        var line = new LineString(CreatePolygonShell(PolygonWinding.Clockwise)[..200]);
        MeasureGeometryAllocations(line).Should().BeLessThan(512);
    }

    [UnitTest]
    public void WriteGeometry_LargeMultiLine_AvoidsPerVertexObjects()
    {
        var line = new LineString(CreatePolygonShell(PolygonWinding.Clockwise)[..200]);
        MeasureGeometryAllocations(new MultiLineString([line])).Should().BeLessThan(5_000);
    }

    [UnitTest]
    public void WriteGeometry_FirstLineInRequest_AvoidsPerRequestFactoryCache()
    {
        var line = new LineString([new Coordinate(1, 2), new Coordinate(3, 4)]) { SRID = 4326 };
        var plain = new WKBWriter(ByteOrder.BigEndian, handleSRID: false).Write(line);
        var withSrid = new WKBWriter(ByteOrder.LittleEndian, true).Write(line);
        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);

        long MeasureFirstWrite(byte[] wkb)
        {
            const int iterations = 16;
            var scopes = Enumerable.Range(0, iterations).Select(_ => CreateSut()).ToArray();
            var start = GC.GetAllocatedBytesForCurrentThread();
            foreach (var scope in scopes)
            {
                buffer.ResetWrittenCount();
                writer.Reset(buffer);
                CreateMembers(scope, AxisOrder.EastNorth).WriteGeometry(writer, wkb);
                writer.Flush();
            }

            return (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
        }

        MeasureFirstWrite(plain);
        MeasureFirstWrite(withSrid);
        var regularBytes = MeasureFirstWrite(withSrid);
        var packedBytes = MeasureFirstWrite(plain);
        output.WriteLine($"Allocated {packedBytes} bytes per first plain line and {regularBytes} with SRID");
        packedBytes.Should().BeLessThan(regularBytes + 256, "both readers should reuse their geometry factories");
    }

    private long MeasureGeometryAllocations(Geometry shape)
    {
        var wkb = new WKBWriter().Write(shape);
        VerifyShape(wkb, AxisOrder.EastNorth, new GeometryLimits());
        var members = CreateMembers(CreateSut(), AxisOrder.EastNorth);
        var buffer = new ArrayBufferWriter<byte>(16_384);
        using var writer = new Utf8JsonWriter(buffer);
        void WriteShape()
        {
            buffer.ResetWrittenCount();
            writer.Reset(buffer);
            members.WriteGeometry(writer, wkb);
            writer.Flush();
        }

        for (var i = 0; i < 5; i++)
        {
            WriteShape();
        }

        const int iterations = 32;
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            WriteShape();
        }

        var bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
        output.WriteLine($"Allocated {bytes} bytes per {shape.NumPoints}-point {shape.GeometryType}");
        return bytes;
    }

    private static Coordinate[] CreatePolygonShell(PolygonWinding winding, double radius = 1)
    {
        var shell = new Coordinate[271];
        for (var i = 0; i < shell.Length - 1; i++)
        {
            var angle = 2 * Math.PI * i / (shell.Length - 1);
            shell[i] = new Coordinate(-157 + radius * Math.Cos(angle), 21 + radius * Math.Sin(angle));
        }

        shell[^1] = shell[0].Copy();
        if (winding == PolygonWinding.Clockwise)
        {
            Array.Reverse(shell);
        }

        return shell;
    }
}

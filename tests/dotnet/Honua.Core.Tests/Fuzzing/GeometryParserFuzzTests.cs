// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Geometries;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Validation;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Fuzzing;

public sealed class GeometryParserFuzzTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task WktAndGeometryValueParser_SeededFuzz_RoundTripsAndNeverCrashesOrLeaksNonFinite()
    {
        var rng = new Random(5005);
        var ctx = new WktFuzzContext();
        string[] corpus =
        [
            "POINT(10 20)",
            "SRID=4326;POINT(-122.4 37.7)",
            "LINESTRING(0 0, 1 1, 2 0)",
            "POLYGON((0 0, 10 0, 10 10, 0 10, 0 0))",
            "MULTIPOINT((0 0),(1 1))",
            "GEOMETRYCOLLECTION(POINT(0 0), LINESTRING(0 0, 1 1))",
            "0101000000000000000000F03F0000000000000040",
        ];

        for (var i = 0; i < ParserFuzzHelpers.FastFuzzIterationsPerParser; i++)
        {
            var input = i % 2 == 0
                ? ParserFuzzHelpers.MutateString(rng, corpus[rng.Next(corpus.Length)])
                : ParserFuzzHelpers.RandomWkt(rng);
            await CheckWktInputAsync(ctx, input);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task WkbFormatReaderAndScanner_SeededFuzz_NeverThrowsUnexpected()
    {
        var rng = new Random(6006);
        var corpus = BuildWkbCorpus();
        var gWriter = new GeometryWkbWriter();
        var limits = new ImportLimits { MaxMemoryBytes = 64 * 1024, MaxWkbSize = 16 * 1024, MaxVertices = 50_000, MaxRings = 1_000 };
        var processed = 0;

        for (var i = 0; i < ParserFuzzHelpers.FastFuzzIterationsPerParser; i++)
        {
            var data = NextWkbPayload(rng, corpus, i);
            await CheckWkbPayloadAsync(data, limits, gWriter);
            processed++;
        }

        processed.Should().Be(ParserFuzzHelpers.FastFuzzIterationsPerParser);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamingGeoJsonReader_SeededFuzz_NeverThrowsUnexpected()
    {
        var rng = new Random(7007);
        var reader = new StreamingGeoJsonReader(new ImportLimits
        {
            MaxSingleFeatureBytes = 64 * 1024,
            MaxFeaturesPerFile = 200,
            MaxVertices = 50_000,
            MaxRings = 1_000,
            StreamBufferSize = 64,
        });
        string[] corpus =
        [
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"a"}}]}""",
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,1],[0,0]]]},"properties":{}}]}""",
            """{"type":"Feature","geometry":null,"properties":{"id":1,"ID":2}}""",
            """{"type":"Point","coordinates":[10,20]}""",
        ];

        for (var i = 0; i < ParserFuzzHelpers.FastFuzzIterationsPerParser; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(ParserFuzzHelpers.MutateString(rng, corpus[rng.Next(corpus.Length)]));
            var chunkSize = (i % 3) switch { 0 => Math.Max(1, bytes.Length), 1 => 1, _ => 3 };
            await CheckGeoJsonBytesAsync(reader, bytes, chunkSize);
        }
    }

    private sealed class WktFuzzContext
    {
        public WKTReader WktReader { get; } = GeometryValueParser.CreateWktReader();
        public WKBReader WkbReader { get; } = GeometryValueParser.CreateWkbReader();
        public WKTWriter WktWriter { get; } = new();
        public GeometryWkbWriter WkbWriter { get; } = new();
        public WktReadOptions Options { get; } = new() { MaxRecordBytes = 64 * 1024, MaxVertices = 50_000 };
    }

    private static async Task CheckWktInputAsync(WktFuzzContext ctx, string input)
    {
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(input));
        try
        {
            await foreach (var feature in WktFormatReader.ReadStreamingAsync(ms, ctx.Options, CancellationToken.None))
            {
                AssertWktRoundTrip(ctx, feature.Geometry);
            }
        }
        catch (InvalidDataException)
        {
            // Expected for malformed/oversized WKT records.
        }

        var parsed = GeometryValueParser.TryParse(input, ctx.WktReader, ctx.WkbReader);
        if (parsed is not null && !parsed.IsEmpty)
        {
            FiniteCoordinateValidator.HasOnlyFiniteCoordinates(parsed).Should().BeTrue();
        }

        CheckGuardedWktRoundTrip(ctx.WkbWriter, input);
    }

    private static void AssertWktRoundTrip(WktFuzzContext ctx, Geometry? geometry)
    {
        if (geometry is null || geometry.IsEmpty)
        {
            return;
        }

        FiniteCoordinateValidator.HasOnlyFiniteCoordinates(geometry).Should().BeTrue();
        var rt = ctx.WktReader.Read(ctx.WktWriter.Write(geometry));
        rt.GeometryType.Should().Be(geometry.GeometryType);
        rt.NumPoints.Should().Be(geometry.NumPoints);
    }

    private static void CheckGuardedWktRoundTrip(GeometryWkbWriter wkbWriter, string input)
    {
        try
        {
            var guarded = FilterParserGeometryGuard.ParseWktGeometry(input, "fuzz");
            if (!guarded.IsEmpty)
            {
                var rt = FilterParserGeometryGuard.ParseWkbGeometry(wkbWriter.Write(guarded), "fuzz");
                rt.GeometryType.Should().Be(guarded.GeometryType);
                rt.NumPoints.Should().Be(guarded.NumPoints);
            }
        }
        catch (ArgumentException)
        {
            // Expected for rejected WKT input.
        }
    }

    private static byte[][] BuildWkbCorpus()
    {
        var factory = new GeometryFactory();
        var writer = new WKBWriter();
        return
        [
            writer.Write(factory.CreatePoint(new Coordinate(10, 20))),
            writer.Write(factory.CreateLineString([new Coordinate(0, 0), new Coordinate(1, 1)])),
            writer.Write(factory.CreatePolygon([new Coordinate(0, 0), new Coordinate(1, 0), new Coordinate(1, 1), new Coordinate(0, 1), new Coordinate(0, 0)])),
            writer.Write(factory.CreateGeometryCollection([factory.CreatePoint(new Coordinate(1, 2))])),
        ];
    }

    private static byte[] NextWkbPayload(Random rng, byte[][] corpus, int index)
    {
        if (index % 2 == 0)
        {
            return ParserFuzzHelpers.MutateBytes(rng, corpus[rng.Next(corpus.Length)]);
        }

        var data = new byte[rng.Next(0, 96)];
        rng.NextBytes(data);
        return data;
    }

    private static async Task CheckWkbPayloadAsync(byte[] data, ImportLimits limits, GeometryWkbWriter gWriter)
    {
        var scanner = new WkbGeometryScanner(data);
        _ = scanner.ScanRoot();

        await using var ms = new MemoryStream(data);
        try
        {
            await foreach (var feature in WkbFormatReader.ReadStreamingAsync(ms, limits, CancellationToken.None))
            {
                if (feature.Geometry is not null && !feature.Geometry.IsEmpty)
                {
                    _ = gWriter.Write(feature.Geometry);
                }
            }
        }
        catch (InvalidDataException)
        {
            // Expected for malformed/truncated WKB payloads.
        }
    }

    private static async Task CheckGeoJsonBytesAsync(StreamingGeoJsonReader reader, byte[] bytes, int chunkSize)
    {
        await using (var readStream = new FragmentedStream(bytes, chunkSize))
        {
            try
            {
                await foreach (var feature in reader.ReadFeaturesAsync(readStream, CancellationToken.None))
                {
                    if (feature.Geometry is not null && !feature.Geometry.IsEmpty)
                    {
                        FiniteCoordinateValidator.HasOnlyFiniteCoordinates(feature.Geometry).Should().BeTrue();
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
            {
                // Expected for malformed/oversized GeoJSON streams.
            }
        }

        await using (var validateStream = new FragmentedStream(bytes, chunkSize))
        {
            try
            {
                _ = await reader.ValidateAsync(validateStream, CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
            {
                // Expected for malformed/oversized GeoJSON streams.
            }
        }
    }

    private sealed class FragmentedStream(byte[] data, int maxChunk) : Stream
    {
        private int _pos;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _pos;
            set => _pos = (int)value;
        }

        public override void Flush()
        {
            // Read-only test stream; nothing to flush.
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, maxChunk), data.Length - _pos);
            if (n <= 0)
            {
                return 0;
            }

            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _pos + offset,
                SeekOrigin.End => data.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            _pos = (int)Math.Clamp(target, 0, data.Length);
            return _pos;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

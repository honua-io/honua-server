// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.NlQuery.Domain;
using Honua.Core.Features.NlQuery.Services;
using Honua.Core.Features.Spec.Canonical;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Core.Queries.Filters.OData;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using ConvertedType = Parquet.Meta.ConvertedType;
using SchemaElement = Parquet.Meta.SchemaElement;

namespace Honua.Core.Tests;

[Protocol(ProtocolNames.TestQuality)]
public sealed class AuditFix_DbGeometry_Batch1Tests
{
    // --- CORE-06 / GEXP-07: CompactThriftReader SkipBytes & length overflow ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void CompactThriftReader_SkipBytesOverflow_ThrowsInvalidDataException()
    {
        // Field 1 type=Binary (0x18), varint length 0x7FFFFFFF (FF FF FF FF 07), trailing stop (0x00)
        byte[] footer = [0x18, 0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0x00];
        using var ms = BuildMinimalParquet(footer);

        Action act = () => ParquetGeospatialSchemaReader.Read(ms);
        act.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void CompactThriftReader_UnsignedLengthOverflow_ThrowsInvalidDataException()
    {
        // Field 1 type=Binary (0x18), varint length 0x80000000 (80 80 80 80 08), trailing stop (0x00)
        byte[] footer = [0x18, 0x80, 0x80, 0x80, 0x80, 0x08, 0x00];
        using var ms = BuildMinimalParquet(footer);

        Action act = () => ParquetGeospatialSchemaReader.Read(ms);
        act.Should().Throw<InvalidDataException>();
    }

    // --- CORE-11 / GEXP-09: GdbVarInt overflow & GdbGeometryReader BuildPolygon ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void GdbVarInt_ReadVarInt_SignBitOverflowThrowsInvalidData()
    {
        // Positive value with bit 63 set after << 6: first byte = 0x80 (continuation, positive, low=0),
        // followed by ReadVarUInt returning 1UL << 57 (9 bytes: 0x80 * 8 + 0x02).
        byte[] payload = [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02];
        var offset = 0;

        Action act = () => GdbVarInt.ReadVarInt(payload, ref offset);
        act.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void GdbGeometryReader_BuildPolygon_AssignsHoleToContainingShellRegardlessOfOrder()
    {
        var geomDef = new GdbGeometryDef { XOrigin = 0, YOrigin = 0, XYScale = 1 };
        var reader = new GdbGeometryReader(new GeometryFactory(), geomDef);

        // ShellA (0..10 CW), ShellB (20..30 CW), HoleInA (2..8 CCW)
        var blob = BuildGdbPolygonBlob(
        [
            [(0, 0), (0, 10), (10, 10), (10, 0), (0, 0)],
            [(20, 0), (20, 10), (30, 10), (30, 0), (20, 0)],
            [(2, 2), (8, 2), (8, 8), (2, 8), (2, 2)]
        ]);

        var geom = reader.ReadGeometry(blob);
        var mp = geom.Should().BeOfType<MultiPolygon>().Subject;
        mp.NumGeometries.Should().Be(2);

        var polyA = (Polygon)mp.GetGeometryN(0);
        var polyB = (Polygon)mp.GetGeometryN(1);
        polyA.NumInteriorRings.Should().Be(1);
        polyB.NumInteriorRings.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void GdbGeometryReader_BuildPolygon_CcwOnlyMultiRingFallsBackToShells()
    {
        var geomDef = new GdbGeometryDef { XOrigin = 0, YOrigin = 0, XYScale = 1 };
        var reader = new GdbGeometryReader(new GeometryFactory(), geomDef);

        var blob = BuildGdbPolygonBlob(
        [
            [(0, 0), (10, 0), (10, 10), (0, 10), (0, 0)],
            [(20, 0), (30, 0), (30, 10), (20, 10), (20, 0)]
        ]);

        var geom = reader.ReadGeometry(blob);
        var mp = geom.Should().BeOfType<MultiPolygon>().Subject;
        mp.NumGeometries.Should().Be(2);
    }

    // --- CORE-13 & GEXP-13: KML and GML IsEmptyElement & double.IsFinite ---

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task KmlFormatReader_SelfClosingExtendedData_DoesNotSwallowRemainingPlacemarks()
    {
        const string kml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>A</name>
                  <ExtendedData/>
                  <Point><coordinates>1,2</coordinates></Point>
                </Placemark>
                <Placemark/>
                <Placemark>
                  <name>B</name>
                  <Point><coordinates>3,4</coordinates></Point>
                </Placemark>
              </Document>
            </kml>
            """;

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(kml));
        var features = new List<IFeature>();
        await foreach (var f in KmlFormatReader.ReadStreamingAsync(ms, CancellationToken.None))
        {
            features.Add(f);
        }

        features.Should().HaveCount(3);
        features[0].Geometry.Should().BeOfType<Point>();
        features[2].Geometry.Should().BeOfType<Point>();
        features[2].Attributes["name"].Should().Be("B");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GmlFormatReader_SelfClosingMembersAndNonFiniteCoords_HandledSafely()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0"
                                   xmlns:gml="http://www.opengis.net/gml/3.2"
                                   xmlns:app="http://example.com/app">
              <wfs:member/>
              <wfs:member><app:Item/></wfs:member>
              <wfs:member>
                <app:Item>
                  <app:name>bad</app:name>
                  <app:geom><gml:Point><gml:pos>NaN Infinity</gml:pos></gml:Point></app:geom>
                </app:Item>
              </wfs:member>
              <wfs:member>
                <app:Item>
                  <app:name>good</app:name>
                  <app:geom><gml:Point><gml:pos>10 20</gml:pos></gml:Point></app:geom>
                </app:Item>
              </wfs:member>
            </wfs:FeatureCollection>
            """;

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(gml));
        var features = new List<IFeature>();
        await foreach (var f in GmlFormatReader.ReadStreamingAsync(ms, CancellationToken.None))
        {
            features.Add(f);
        }

        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>();
        features[1].Geometry.Should().BeOfType<Point>();
        features[1].Attributes["name"].Should().Be("good");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task KmlFormatReader_NonFiniteCoordinates_MarkedUnreadable()
    {
        const string kml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <Point><coordinates>NaN,Infinity</coordinates></Point>
                </Placemark>
              </Document>
            </kml>
            """;

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(kml));
        var features = new List<IFeature>();
        await foreach (var f in KmlFormatReader.ReadStreamingAsync(ms, CancellationToken.None))
        {
            features.Add(f);
        }

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>();
    }

    // --- GEXP-04 (CRITICAL): Cql2Parser.ParsePowerTerm depth guard ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void Cql2Parser_ChainedPowerTerm_EnforcesMaxDepthDuringParsing()
    {
        var input = string.Join("^", Enumerable.Repeat("1", 500)) + " = 1";
        var parser = new Cql2Parser();

        var ex = Assert.Throws<ArgumentException>(() => parser.Parse(input));
        ex.InnerException.Should().NotBeNull();
        ex.InnerException!.Message.Should().Contain("maximum nesting depth");
    }

    // --- GEXP-05: Fes20Parser multi-part vertex budget + IsFinite ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void Fes20Parser_MultiLineString_RejectsCumulativeVerticesExceedingCap()
    {
        var coords = string.Join(" ", Enumerable.Range(0, 20_000).Select(i => $"{i} {i}"));
        var xml = $"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:MultiCurve srsName="EPSG:4326">
                  <gml:curveMember><gml:LineString><gml:posList>{coords}</gml:posList></gml:LineString></gml:curveMember>
                  <gml:curveMember><gml:LineString><gml:posList>{coords}</gml:posList></gml:LineString></gml:curveMember>
                  <gml:curveMember><gml:LineString><gml:posList>{coords}</gml:posList></gml:LineString></gml:curveMember>
                </gml:MultiCurve>
              </fes:Intersects>
            </fes:Filter>
            """;

        Action act = () => Fes20Parser.ParseFilter(XElement.Parse(xml));
        act.Should().Throw<Fes20ParseException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void Fes20Parser_PosListAndDistance_RejectNonFiniteAndOverflow()
    {
        const string nonFinitePosList = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:LineString srsName="EPSG:4326">
                  <gml:posList>0 0 NaN Infinity</gml:posList>
                </gml:LineString>
              </fes:Intersects>
            </fes:Filter>
            """;

        const string overflowDistance = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:DWithin>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Point srsName="EPSG:4326"><gml:pos>0 0</gml:pos></gml:Point>
                <fes:Distance uom="km">1e308</fes:Distance>
              </fes:DWithin>
            </fes:Filter>
            """;

        Assert.Throws<Fes20ParseException>(() => Fes20Parser.ParseFilter(XElement.Parse(nonFinitePosList)));
        Assert.Throws<Fes20ParseException>(() => Fes20Parser.ParseFilter(XElement.Parse(overflowDistance)));
    }

    // --- GEXP-06: ODataFilterParser ge/le NULL = NULL ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void ODataFilterParser_GeAndLeOnNullableProperties_IncludeNullEqualsNull()
    {
        var geExpr = new ODataFilterParser().Parse("a ge b");
        var geBinary = geExpr.Should().BeOfType<BinaryExpression>().Subject;
        geBinary.Operator.Should().Be(BinaryOperator.Or);
        geBinary.Left.Should().BeOfType<BinaryExpression>().Which.Operator.Should().Be(BinaryOperator.GreaterThanOrEqual);

        var leExpr = new ODataFilterParser().Parse("a le b");
        var leBinary = leExpr.Should().BeOfType<BinaryExpression>().Subject;
        leBinary.Operator.Should().Be(BinaryOperator.Or);
        leBinary.Left.Should().BeOfType<BinaryExpression>().Which.Operator.Should().Be(BinaryOperator.LessThanOrEqual);
    }

    // --- GEXP-08: GeoParquetNestedScalarWriter decimal scale bounds ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void GeoParquetNestedScalarWriter_InvalidDecimalScale_ThrowsInvalidDataException()
    {
        var schema = new SchemaElement
        {
            Name = "amount",
            Type = Parquet.Meta.Type.INT32,
            ConvertedType = ConvertedType.DECIMAL,
            Precision = 10,
            Scale = int.MaxValue
        };

        var writer = new GeoParquetNestedScalarWriter(schema);
        using var ms = new MemoryStream();
        using var json = new Utf8JsonWriter(ms);

        Action act = () => writer.Write(json, new[] { 42 }, 0);
        act.Should().Throw<InvalidDataException>();
    }

    // --- GEXP-10: WkbFormatReader & GeometryValueParser nesting depth ---

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task WkbFormatReader_DeeplyNestedGeometryCollection_ThrowsInvalidDataException()
    {
        var wkb = BuildNestedWkbGeometryCollection(100);
        await using var ms = new MemoryStream(wkb);

        var count = 0;
        Func<Task> act = async () =>
        {
            await foreach (var _ in WkbFormatReader.ReadStreamingAsync(ms, CancellationToken.None))
            {
                count++;
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>();
        count.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void GeometryValueParser_DeeplyNestedWktAndWkbHex_ReturnsNullSafely()
    {
        var deepWkt = string.Concat(Enumerable.Repeat("GEOMETRYCOLLECTION(", 64))
            + "POINT (0 0)"
            + new string(')', 64);
        var deepWkbHex = Convert.ToHexString(BuildNestedWkbGeometryCollection(64));

        var wktReader = new WKTReader();
        var wkbReader = GeometryValueParser.CreateWkbReader();

        GeometryValueParser.TryParse(deepWkt, wktReader, wkbReader).Should().BeNull();
        GeometryValueParser.TryParse(deepWkbHex, wktReader, wkbReader).Should().BeNull();
    }

    // --- GEXP-11: GeoServicesJsonFormatReader non-seekable stream limit ---

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GeoServicesJsonFormatReader_NonSeekableStreamExceedingLimit_ThrowsInvalidDataException()
    {
        var payload = Encoding.UTF8.GetBytes("{\"features\":[" + new string(' ', 512) + "]}");
        var limits = new ImportLimits { MaxMemoryBytes = 128 };

        var count = 0;
        await using var nonSeekable = new NonSeekableReadStream(payload);
        Func<Task> act = async () =>
        {
            await foreach (var _ in GeoServicesJsonFormatReader.ReadStreamingAsync(nonSeekable, new(limits), CancellationToken.None))
            {
                count++;
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>();
        count.Should().Be(0);

        await using var nonSeekable2 = new NonSeekableReadStream(payload);
        Func<Task> inspectAct = () => GeoServicesJsonFormatReader.InspectCoordinateSystemAsync(nonSeekable2, limits, CancellationToken.None);
        await inspectAct.Should().ThrowAsync<InvalidDataException>();
    }

    // --- GEXP-12 & GEXP-13: CsvFormatReader & StreamingGeoJsonReader ---

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task CsvFormatReader_CollidingHeadersAndNonFiniteCoords_HandledSafely()
    {
        const string csv = "a_2,a,a,lon,lat\n1,2,3,NaN,Infinity\n4,5,6,10.5,20.5\n";
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var features = new List<IFeature>();
        await foreach (var f in CsvFormatReader.ReadStreamingAsync(ms, CancellationToken.None))
        {
            features.Add(f);
        }

        features.Should().HaveCount(2);
        features[0].Geometry.Should().BeNull();
        features[1].Geometry.Should().BeOfType<Point>();
        features[1].Attributes.Exists("a_2").Should().BeTrue();
        features[1].Attributes.Exists("a").Should().BeTrue();
        features[1].Attributes.Exists("a_3").Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task StreamingGeoJsonReader_DuplicatePropertyKeys_DoesNotThrowArgumentException()
    {
        const string geoJson = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","properties":{"k":1,"k":2},"geometry":{"type":"Point","coordinates":[0,0]}}
            ]}
            """;

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(geoJson));
        var features = new List<IFeature>();
        await foreach (var f in new StreamingGeoJsonReader().ReadFeaturesAsync(ms, CancellationToken.None))
        {
            features.Add(f);
        }

        features.Should().ContainSingle();
        features[0].Attributes["k"].Should().Be(2L);
    }

    // --- NLQ-02: FilterPlanCompiler depth/node/distance/string limits ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void FilterPlanCompiler_EnforcesNestingDepthDistanceAndStringLengthLimits()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource:places", Name = "places" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape"
            }
        };

        // Deeply nested plan (60 levels)
        var leaf = new FilterPlanClause
        {
            Type = "comparison",
            Comparison = new ComparisonClause { Property = "name", Operator = "eq", Value = "a" }
        };
        var current = leaf;
        for (var i = 0; i < 60; i++)
        {
            current = new FilterPlanClause
            {
                Type = "nested",
                Nested = new NestedClause { Combinator = FilterPlanCombinator.And, Clauses = [current] }
            };
        }

        var deepPlan = new FilterPlan { Combinator = FilterPlanCombinator.And, Clauses = [current] };
        FilterPlanCompiler.DescribeStructureFailure(deepPlan).Should().NotBeNull();
        FilterPlanCompiler.Compile(deepPlan, resource).IsSuccess.Should().BeFalse();

        // Overflowing dwithin distance
        using var geomDoc = JsonDocument.Parse("{\"type\":\"Point\",\"coordinates\":[0,0]}");
        var overflowPlan = new FilterPlan
        {
            Combinator = FilterPlanCombinator.And,
            Clauses =
            [
                new FilterPlanClause
                {
                    Type = "spatial",
                    Spatial = new SpatialClause
                    {
                        Operator = "dwithin",
                        Geometry = geomDoc.RootElement.Clone(),
                        Distance = 1e308,
                        DistanceUnit = "km"
                    }
                }
            ]
        };
        FilterPlanCompiler.Compile(overflowPlan, resource).IsSuccess.Should().BeFalse();

        // Oversized string literal
        var bigStringPlan = new FilterPlan
        {
            Combinator = FilterPlanCombinator.And,
            Clauses =
            [
                new FilterPlanClause
                {
                    Type = "comparison",
                    Comparison = new ComparisonClause
                    {
                        Property = "name",
                        Operator = "eq",
                        Value = new string('x', 100_000)
                    }
                }
            ]
        };
        FilterPlanCompiler.Compile(bigStringPlan, resource).IsSuccess.Should().BeFalse();
    }

    // --- NLQ-04: SpecJsonReader WKT nesting guard ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void SpecJsonReader_DeeplyNestedWkt_ThrowsArgumentException()
    {
        var deepWkt = string.Concat(Enumerable.Repeat("GEOMETRYCOLLECTION(", 64))
            + "POINT (0 0)"
            + new string(')', 64);
        var json = $$"""
            {
              "grammar": "honua.spec.v1",
              "kind": "analysis",
              "outputs": [
                { "id": "g", "expr": { "type": "geometry", "wkt": "{{deepWkt}}" } }
              ]
            }
            """;

        Action act = () => SpecJsonReader.Read(json);
        act.Should().Throw<ArgumentException>().WithMessage("*maximum nesting depth*");
    }

    // --- Helpers ---

    private static MemoryStream BuildMinimalParquet(byte[] footer)
    {
        var ms = new MemoryStream();
        ms.Write("PAR1"u8);
        ms.Write(footer);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, footer.Length);
        ms.Write(len);
        ms.Write("PAR1"u8);
        ms.Position = 0;
        return ms;
    }

    private static byte[] BuildNestedWkbGeometryCollection(int depth)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[9];
        header[0] = 1; // little endian
        BinaryPrimitives.WriteUInt32LittleEndian(header[1..5], 7); // GeometryCollection
        BinaryPrimitives.WriteUInt32LittleEndian(header[5..9], 1); // 1 child
        for (var i = 0; i < depth; i++)
        {
            ms.Write(header);
        }

        ms.Write(new WKBWriter().Write(new Point(0, 0)));
        return ms.ToArray();
    }

    private static byte[] BuildGdbPolygonBlob((int X, int Y)[][] rings)
    {
        using var ms = new MemoryStream();
        WriteVarUInt(ms, 5); // ShptArea
        var totalPoints = rings.Sum(r => r.Length);
        WriteVarUInt(ms, (ulong)totalPoints);
        WriteVarUInt(ms, (ulong)rings.Length);
        WriteVarUInt(ms, 0); // xmin
        WriteVarUInt(ms, 0); // ymin
        WriteVarUInt(ms, 100); // width
        WriteVarUInt(ms, 100); // height
        for (var i = 0; i < rings.Length - 1; i++)
        {
            WriteVarUInt(ms, (ulong)rings[i].Length);
        }

        var prevX = 0L;
        var prevY = 0L;
        foreach (var ring in rings)
        {
            foreach (var (x, y) in ring)
            {
                WriteGdbVarInt(ms, x - prevX);
                WriteGdbVarInt(ms, y - prevY);
                prevX = x;
                prevY = y;
            }
        }

        return ms.ToArray();
    }

    private static void WriteVarUInt(Stream ms, ulong value)
    {
        while (value >= 0x80)
        {
            ms.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        ms.WriteByte((byte)value);
    }

    private static void WriteGdbVarInt(Stream ms, long value)
    {
        var neg = value < 0;
        var mag = (ulong)(neg ? -value : value);
        byte first = (byte)(mag & 0x3F);
        if (neg)
        {
            first |= 0x40;
        }

        mag >>= 6;
        if (mag > 0)
        {
            first |= 0x80;
            ms.WriteByte(first);
            WriteVarUInt(ms, mag);
        }
        else
        {
            ms.WriteByte(first);
        }
    }

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(count, data.Length - _pos);
            if (available <= 0)
            {
                return 0;
            }

            Array.Copy(data, _pos, buffer, offset, available);
            _pos += available;
            return available;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

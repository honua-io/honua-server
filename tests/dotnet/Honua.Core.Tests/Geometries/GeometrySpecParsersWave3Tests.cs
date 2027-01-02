// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Spec.Canonical;
using Honua.Core.Features.Spec.Domain;
using Honua.Core.Features.Spec.Grammar;
using Honua.Core.Geometries;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.OData;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Core.Tests.Geometries;

[Protocol(ProtocolNames.TestQuality)]
public sealed class GeometrySpecParsersWave3Tests
{
    private const uint GdbHasMFlag = 0x40000000;

    // --- DOS-4 / GEOM-2: SpecParser recursion depth and bounded WKT parsing ---

    [UnitTest]
    [Operation(Operations.Query)]
    public void SpecParser_DeeplyNestedArrays_ReturnsParseErrorDiagnosticWithoutStackOverflow()
    {
        const int nesting = 200;
        var text = "grammar \"v1.0\"\nmap { layers = "
            + new string('[', nesting)
            + "1"
            + new string(']', nesting)
            + " }";

        var result = new SpecParser().Parse(text);

        result.IsSuccess.Should().BeFalse();
        result.Diagnostics.Should().Contain(d =>
            d.Severity == SpecDiagnosticSeverity.Error
            && d.Code == SpecDiagnosticCode.ParseError
            && d.Message.Contains("nesting depth", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void SpecParser_DeeplyNestedObjects_ReturnsParseErrorDiagnosticWithoutStackOverflow()
    {
        const int nesting = 200;
        var builder = new StringBuilder("grammar \"v1.0\"\nsource s ");
        for (var i = 0; i < nesting; i++)
        {
            builder.Append("{ a = ");
        }

        builder.Append('1');
        for (var i = 0; i < nesting; i++)
        {
            builder.Append(" }");
        }

        var result = new SpecParser().Parse(builder.ToString());

        result.IsSuccess.Should().BeFalse();
        result.Diagnostics.Should().Contain(d =>
            d.Severity == SpecDiagnosticSeverity.Error
            && d.Code == SpecDiagnosticCode.ParseError
            && d.Message.Contains("nesting depth", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void SpecParser_DeeplyNestedWktGeometry_ReturnsSyntaxErrorDiagnosticWithoutStackOverflow()
    {
        const int nesting = 100;
        var deepWkt = string.Concat(Enumerable.Repeat("GEOMETRYCOLLECTION(", nesting))
            + "POINT (0 0)"
            + new string(')', nesting);
        var text = $"grammar \"v1.0\"\nsource a {{ type = \"layer\", ref = \"x\" }}\nscope {{ target = @a, where = {deepWkt} }}";

        var result = new SpecParser().Parse(text);

        result.IsSuccess.Should().BeFalse();
        result.Diagnostics.Should().Contain(d =>
            d.Severity == SpecDiagnosticSeverity.Error
            && d.Code == SpecDiagnosticCode.SyntaxError
            && d.Message.Contains("Invalid WKT literal", StringComparison.Ordinal));
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData("POINT(NaN 0)")]
    [InlineData("POINT(1e999 0)")]
    public void SpecParser_NonFiniteWktGeometry_ReturnsSyntaxErrorDiagnostic(string wkt)
    {
        var text = $"grammar \"v1.0\"\nsource a {{ type = \"layer\", ref = \"x\" }}\nscope {{ target = @a, where = {wkt} }}";

        var result = new SpecParser().Parse(text);

        result.IsSuccess.Should().BeFalse();
        result.Diagnostics.Should().Contain(d =>
            d.Severity == SpecDiagnosticSeverity.Error
            && d.Code == SpecDiagnosticCode.SyntaxError);
    }

    // --- GEOM-3: Coordinate finiteness in FilterParserGeometryGuard, OData, SpecJsonReader, AntimeridianCutter ---

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData("POINT(NaN 0)")]
    [InlineData("POINT(Infinity 0)")]
    [InlineData("POINT(1e999 0)")]
    [InlineData("POINT Z(0 0 Infinity)")]
    [InlineData("POINT M(0 0 -Infinity)")]
    public void FilterParserGeometryGuard_ParseWktGeometry_RejectsNonFiniteCoordinates(string wkt)
    {
        Action act = () => FilterParserGeometryGuard.ParseWktGeometry(wkt, "test WKT");

        act.Should().Throw<ArgumentException>().WithMessage("*non-finite*");
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData("{\"type\":\"Point\",\"coordinates\":[1e999,0]}")]
    [InlineData("{\"type\":\"Point\",\"coordinates\":[-1e999,0]}")]
    [InlineData("{\"type\":\"Point\",\"coordinates\":[0,0,1e999]}")]
    public void FilterParserGeometryGuard_ParseGeoJsonGeometry_RejectsNonFiniteCoordinates(string geoJson)
    {
        Action act = () => FilterParserGeometryGuard.ParseGeoJsonGeometry(geoJson, "test GeoJSON");

        act.Should().Throw<ArgumentException>().WithMessage("*non-finite*");
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData("geo.intersects(geom, geography'LINESTRING(0 0, 1e999 0)')")]
    [InlineData("geo.intersects(geom, geography'POLYGON((0 0, 1e999 0, 1e999 1, 0 1, 0 0))')")]
    [InlineData("geo.intersects(geom, geography'POINT(NaN 0)')")]
    public void ODataFilterParser_NonFiniteGeographyLiteral_ThrowsParseException(string filter)
    {
        var parser = new ODataFilterParser();

        Action act = () => parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void AntimeridianCutter_CrossesAntimeridian_ReturnsFalseForNonFiniteCoordinates()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var line = factory.CreateLineString([new Coordinate(0, 0), new Coordinate(double.PositiveInfinity, 0)]);

        AntimeridianCutter.CrossesAntimeridian(line).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void SpecJsonReader_NonFiniteWktGeometry_ThrowsArgumentException()
    {
        const string json = """
            {
              "grammar": "honua.spec.v1",
              "kind": "analysis",
              "outputs": [
                { "id": "g", "expr": { "type": "geometry", "wkt": "POINT(1e999 0)" } }
              ]
            }
            """;

        Action act = () => SpecJsonReader.Read(json);

        act.Should().Throw<ArgumentException>().WithMessage("*non-finite*");
    }

    // --- GEOM-4: AntimeridianCutter continuous ring unwrap & TopologyException guard ---

    [UnitTest]
    [Operation(Operations.Validation)]
    public void AntimeridianCutter_PolygonCrossingBothZeroAnd180WithNonZeroWinding_DoesNotThrowTopologyException()
    {
        var polygon = ReadGeographic("POLYGON ((170 0, -170 0, -170 20, -10 20, 10 10, 170 20, 170 0))");

        var cut = AntimeridianCutter.Cut(polygon);

        cut.IsValid.Should().BeTrue();
        cut.Should().BeSameAs(polygon);
    }

    [UnitTest]
    [Operation(Operations.Validation)]
    public void AntimeridianCutter_PolygonCrossingBothZeroAnd180WithClosedUnwrap_SplitsCleanly()
    {
        var polygon = ReadGeographic(
            "POLYGON ((10 0, -10 0, -170 0, 170 0, 170 10, -170 10, -10 10, 10 10, 10 0))");

        var cut = AntimeridianCutter.Cut(polygon);

        var multi = cut.Should().BeOfType<MultiPolygon>().Subject;
        multi.IsValid.Should().BeTrue();
        multi.Area.Should().BeApproximately(2000d, 1e-6);
        multi.Coordinates.Should().OnlyContain(c => c.X >= -180d && c.X <= 180d);
    }

    [UnitTest]
    [Operation(Operations.Validation)]
    public void AntimeridianCutter_CrossingPolygonWithHoleOnNegativeSide_PreservesHole()
    {
        var polygon = ReadGeographic(
            "POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0), (-176 2, -174 2, -174 8, -176 8, -176 2))");

        var cut = AntimeridianCutter.Cut(polygon);

        var multi = cut.Should().BeOfType<MultiPolygon>().Subject;
        multi.IsValid.Should().BeTrue();
        multi.Area.Should().BeApproximately((20 * 10) - (2 * 6), 1e-6);
    }

    [UnitTest]
    [Operation(Operations.Validation)]
    public async Task FeatureMutationValidator_PolygonCrossingZeroAnd180_SucceedsWithoutTopologyException()
    {
        var validator = Substitute.For<IGeometryValidator>();
        validator.ValidateCompleteAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GeometryValidationResult.Success()));
        validator.ValidateWkb(Arg.Any<byte[]?>()).Returns(GeometryValidationResult.Success());

        var mutationValidator = new FeatureMutationValidator(validator);
        var polygon = ReadGeographic("POLYGON ((170 0, -170 0, -170 20, -10 20, 10 10, 170 20, 170 0))");
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true).Write(polygon);
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource:polys", Name = "polys" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Polygon,
                PrimaryGeometryField = "shape"
            }
        };

        var result = await mutationValidator.ValidateGeometryAsync(resource, wkb, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Geometry.Should().NotBeNullOrEmpty();
    }

    // --- GEOM-5: GeoServicesJsonFormatReader finiteness & Z/M preservation ---

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("""{"spatialReference":{"wkid":4326},"features":[{"geometry":{"x":1e999,"y":0}}]}""")]
    [InlineData("""{"spatialReference":{"wkid":4326},"features":[{"geometry":{"paths":[[[0,0],[1e999,0]]]}}]}""")]
    [InlineData("""{"spatialReference":{"wkid":4326},"features":[{"geometry":{"x":0,"y":0,"z":-1e999}}]}""")]
    public async Task GeoServicesJsonFormatReader_NonFiniteCoordinates_ReportsTheRowUnreadable(string json)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var features = new List<IFeature>();
        await foreach (var feature in GeoServicesJsonFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        var unreadable = features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>().Subject;
        unreadable.FeatureIndex.Should().Be(0);
        unreadable.Geometry.Should().BeNull();
        unreadable.Reason.Should().Contain("outside the range of a double-precision number");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task GeoServicesJsonFormatReader_PreservesZAndMOrdinatesAcrossGeometryTypes()
    {
        const string json = """
            {
              "hasZ": true,
              "hasM": true,
              "spatialReference": { "wkid": 4326 },
              "features": [
                { "geometry": { "x": 1.0, "y": 2.0, "z": 3.5, "m": 4.25 } },
                { "geometry": { "hasZ": false, "hasM": true, "points": [[1, 2, 10.5], [3, 4, 20.5]] } },
                { "geometry": { "paths": [[[0, 0, 10, 100], [1, 1, 20, 200]]] } },
                { "geometry": { "rings": [[[0, 0, 5, 50], [0, 1, 6, 60], [1, 1, 7, 70], [1, 0, 8, 80], [0, 0, 5, 50]]] } }
              ]
            }
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var features = new List<IFeature>();
        await foreach (var feature in GeoServicesJsonFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        features.Should().HaveCount(4);

        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        point.Coordinate.Z.Should().Be(3.5);
        point.Coordinate.M.Should().Be(4.25);

        var multiPoint = features[1].Geometry.Should().BeOfType<MultiPoint>().Subject;
        multiPoint.GetGeometryN(0).Coordinate.M.Should().Be(10.5);
        multiPoint.GetGeometryN(1).Coordinate.M.Should().Be(20.5);
        double.IsNaN(multiPoint.GetGeometryN(0).Coordinate.Z).Should().BeTrue();

        var line = features[2].Geometry.Should().BeOfType<LineString>().Subject;
        line.GetCoordinateN(0).Z.Should().Be(10);
        line.GetCoordinateN(0).M.Should().Be(100);
        line.GetCoordinateN(1).Z.Should().Be(20);
        line.GetCoordinateN(1).M.Should().Be(200);

        var polygon = features[3].Geometry.Should().BeOfType<Polygon>().Subject;
        polygon.Coordinates.Should().AllSatisfy(c =>
        {
            double.IsFinite(c.Z).Should().BeTrue();
            double.IsFinite(c.M).Should().BeTrue();
        });
    }

    // --- GEOM-6: FileGDB scale & origin validation ---

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData(0d, 0d, 0d, false, 0d, 1d, false, 0d, 1d)]
    [InlineData(0d, 0d, double.NaN, false, 0d, 1d, false, 0d, 1d)]
    [InlineData(double.PositiveInfinity, 0d, 1d, false, 0d, 1d, false, 0d, 1d)]
    [InlineData(0d, 0d, 1d, true, 0d, 0d, false, 0d, 1d)]
    [InlineData(0d, 0d, 1d, false, 0d, 1d, true, 0d, 0d)]
    public void GdbGeometryReader_InvalidActiveOriginOrScale_ThrowsInvalidDataException(
        double xOrigin,
        double yOrigin,
        double xyScale,
        bool hasZ,
        double zOrigin,
        double zScale,
        bool hasM,
        double mOrigin,
        double mScale)
    {
        var def = new GdbGeometryDef
        {
            XOrigin = xOrigin,
            YOrigin = yOrigin,
            XYScale = xyScale,
            HasZ = hasZ,
            ZOrigin = zOrigin,
            ZScale = zScale,
            HasM = hasM,
            MOrigin = mOrigin,
            MScale = mScale
        };

        Action act = () => _ = new GdbGeometryReader(new GeometryFactory(), def);

        act.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void GdbGeometryReader_BlobWithMFlagWhenMScaleIsZero_ThrowsUnreadableGeometryException()
    {
        var def = new GdbGeometryDef { XOrigin = 0, YOrigin = 0, XYScale = 1, HasM = false, MScale = 0 };
        var reader = new GdbGeometryReader(new GeometryFactory(), def);

        // General point (52) with HasM flag, X=2, Y=2, M=5
        var blob = EncodeVarUIntBlob(52u | GdbHasMFlag, [2, 2, 5]);

        Action act = () => reader.ReadGeometry(blob);

        act.Should().Throw<UnreadableGeometryException>();
    }

    // --- GEOM-7: WebMercatorRange Z/M preservation & in-range antimeridian cut ---

    [UnitTest]
    [Operation(Operations.Import)]
    public void WebMercatorRange_Fit_LatitudeClippedPolygonZm_PreservesFiniteZAndMOnAllVertices()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var polygon = factory.CreatePolygon(
        [
            new CoordinateZM(0, 80, 100, 10),
            new CoordinateZM(10, 80, 200, 20),
            new CoordinateZM(10, 89, 200, 30),
            new CoordinateZM(0, 89, 100, 40),
            new CoordinateZM(0, 80, 100, 10)
        ]);

        var fitted = WebMercatorRange.Fit(polygon);

        fitted.IsEmpty.Should().BeFalse();
        fitted.EnvelopeInternal.MaxY.Should().BeApproximately(WebMercatorRange.MaxLatitude, 1e-9);
        fitted.Coordinates.Should().AllSatisfy(coord =>
        {
            double.IsFinite(coord.Z).Should().BeTrue();
            double.IsFinite(coord.M).Should().BeTrue();
        });
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void WebMercatorRange_Fit_WrappedPolygonM_PreservesFiniteMOnAllVertices()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var polygon = factory.CreatePolygon(
        [
            new CoordinateM(170, 0, 1),
            new CoordinateM(190, 0, 2),
            new CoordinateM(190, 10, 3),
            new CoordinateM(170, 10, 4),
            new CoordinateM(170, 0, 1)
        ]);

        var fitted = WebMercatorRange.Fit(polygon);

        fitted.IsEmpty.Should().BeFalse();
        fitted.Coordinates.Should().AllSatisfy(coord => double.IsFinite(coord.M).Should().BeTrue());
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void WebMercatorRange_Fit_InRangeAntimeridianCrossingPolygon_CutsAtSeam()
    {
        var polygon = ReadGeographic("POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0))");

        var fitted = WebMercatorRange.Fit(polygon);

        var multi = fitted.Should().BeOfType<MultiPolygon>().Subject;
        multi.NumGeometries.Should().Be(2);
        multi.Area.Should().BeApproximately(200d, 1e-6);
    }

    // --- GEOM-8: CurveGeometryConverter elliptic arc validation ---

    [UnitTheory]
    [Operation(Operations.Validation)]
    [InlineData("""{"curvePaths":[[[10,0],{"a":[[0,5],[0,0],1,0,"bad",10,0.5]}]]}""")]
    [InlineData("""{"curvePaths":[[[10,0],{"a":[[0,5],[0,0],1,0,0,null,0.5]}]]}""")]
    [InlineData("""{"curvePaths":[[[10,0],{"a":[[0,5],[0,0],1,0,0,10,true]}]]}""")]
    [InlineData("""{"curvePaths":[[[10,0],{"a":[[0,5],[0,0],1,0,0,1e-200,1e-200]}]]}""")]
    [InlineData("""{"curvePaths":[[[10,0],{"a":[[0,5],[0,0],1,0,0,1e300,1e100]}]]}""")]
    public void CurveGeometryConverter_DensifyEllipticArc_InvalidOrUnderflowingParameters_ThrowsArgumentException(string json)
    {
        using var document = JsonDocument.Parse(json);
        var part = document.RootElement.GetProperty("curvePaths")[0]
            .EnumerateArray().Select(e => e.Clone()).ToArray();

        Action act = () => CurveGeometryConverter.Densify(part);

        act.Should().Throw<ArgumentException>();
    }

    private static Geometry ReadGeographic(string wkt)
    {
        var geometry = new WKTReader().Read(wkt);
        geometry.SRID = 4326;
        return geometry;
    }

    private static byte[] EncodeVarUIntBlob(uint typeCode, ReadOnlySpan<byte> body)
    {
        using var stream = new MemoryStream();
        ulong value = typeCode;
        while (value >= 0x80)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
        stream.Write(body);
        return stream.ToArray();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void RingOrientationNormalizer_DeeplyNestedGeometryCollection_ThrowsArgumentExceptionInsteadOfStackOverflow()
    {
        var factory = new GeometryFactory();
        Geometry current = factory.CreatePoint(new Coordinate(0, 0));
        for (var i = 0; i < 64; i++)
        {
            current = factory.CreateGeometryCollection([current]);
        }

        var act = () => RingOrientationNormalizer.Normalize(current, wantExteriorCcw: true);

        act.Should().Throw<ArgumentException>().WithMessage("*nesting depth*");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void AntimeridianCutter_ExtremeLongitudeEnvelope_ReturnsOriginalWithoutIntOverflow()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var polygon = factory.CreatePolygon([
            new Coordinate(-1e15, 0),
            new Coordinate(1e15, 0),
            new Coordinate(1e15, 1),
            new Coordinate(-1e15, 1),
            new Coordinate(-1e15, 0)
        ]);

        var result = AntimeridianCutter.Cut(polygon);

        result.Should().BeSameAs(polygon);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void RingClosure_CloseWkbRings_DoesNotPadTwoPointRingInsideNestedCollection()
    {
        // GeometryCollection(MultiPolygon(Polygon(1 ring with 2 distinct points)))
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(7u); // GeometryCollection
        writer.Write(1u);
        writer.Write((byte)1);
        writer.Write(6u); // MultiPolygon
        writer.Write(1u);
        writer.Write((byte)1);
        writer.Write(3u); // Polygon
        writer.Write(1u);
        writer.Write(2u); // 2 points (degenerate)
        writer.Write(0d); writer.Write(0d);
        writer.Write(10d); writer.Write(0d);
        var wkb = stream.ToArray();

        var result = RingClosure.CloseWkbRings(wkb);

        result.Should().Equal(wkb);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void RingClosure_CloseWkbRings_ClosesUnclosedPolygonAlongsideEmptyPolygonInNestedCollection()
    {
        // GeometryCollection(GeometryCollection(POLYGON EMPTY), unclosed triangle)
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(7u); // outer GeometryCollection
        writer.Write(2u);
        writer.Write((byte)1);
        writer.Write(7u); // inner GeometryCollection
        writer.Write(1u);
        writer.Write((byte)1);
        writer.Write(3u); // POLYGON EMPTY
        writer.Write(0u);
        writer.Write((byte)1);
        writer.Write(3u); // unclosed triangle Polygon
        writer.Write(1u);
        writer.Write(3u);
        writer.Write(0d); writer.Write(0d);
        writer.Write(10d); writer.Write(0d);
        writer.Write(5d); writer.Write(5d);
        var wkb = stream.ToArray();

        var result = RingClosure.CloseWkbRings(wkb);

        var repaired = new WKBReader().Read(result);
        repaired.GetGeometryN(1).Should().BeOfType<Polygon>()
            .Which.ExteriorRing.IsClosed.Should().BeTrue();
    }
}

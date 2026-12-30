// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Core.Queries.Filters.OData;
using Honua.Infrastructure.Validation;

namespace Honua.Core.Tests.Fuzzing;

public sealed class ParserFuzzRegressionTests
{
    private const string FesNamespaces =
        "xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\"";

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("SRID=0;MULTIPOINT((1e309 -180, 0.5 -180))")]
    [InlineData("SRID=381e99957 POINT+(")]
    [InlineData("POINT(NaN NaN)")]
    [InlineData("POINT(Infinity 0)")]
    [InlineData("POINT(-Infinity 0)")]
    [InlineData("POINT( 110 2\01e9990)")]
    [InlineData("0101000000000000000000F07F0000000000000000")]
    public void GeometryValueParser_MalformedAndNonFiniteInputs_ReturnsNull(string input)
    {
        var result = GeometryValueParser.TryParse(
            input,
            GeometryValueParser.CreateWktReader(),
            GeometryValueParser.CreateWkbReader());

        result.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GeometryValueParser_PointEmpty_PreservesEmptyGeometry()
    {
        var result = GeometryValueParser.TryParse(
            "POINT EMPTY",
            GeometryValueParser.CreateWktReader(),
            GeometryValueParser.CreateWkbReader());

        result.Should().NotBeNull();
        result!.IsEmpty.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GeometryValueParser_WktWithACharacterOutsideLatin1_IsUnreadable()
    {
        var geometry = GeometryValueParser.TryParse(
            "POINT(1 2)\ufffd", GeometryValueParser.CreateWktReader(), GeometryValueParser.CreateWkbReader());

        geometry.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("SRID=0;MULTIPOINT((1e309 -180, 0.5 -180))")]
    [InlineData("SRID=2147483648;POINT(0 0)")]
    [InlineData("SRID=381e99957 POINT+(")]
    [InlineData("POINT(1 2)\ufffd")]
    public void FilterParserGeometryGuard_ParseWktGeometry_InvalidSyntaxOrOverflow_ThrowsArgumentException(string wkt)
    {
        var act = () => FilterParserGeometryGuard.ParseWktGeometry(wkt, "fuzz");

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("1 2 NaN")]
    [InlineData("1 2 Infinity")]
    [InlineData("1 2 NOT_A_NUMBER")]
    public void Fes20Parser_ThreeDimensionalPosWithNonFiniteZ_ThrowsFes20ParseException(string pos)
    {
        var xml = $"""
            <fes:Filter {FesNamespaces}>
              <fes:Intersects>
                <fes:ValueReference>g</fes:ValueReference>
                <gml:Point srsDimension="3"><gml:pos>{pos}</gml:pos></gml:Point>
              </fes:Intersects>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(xml);

        act.Should().Throw<Fes20ParseException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("0 0 NaN", "1 1 2")]
    [InlineData("0 0 1", "1 1 Infinity")]
    [InlineData("0 0 bad", "1 1 2")]
    public void Fes20Parser_EnvelopeWithInvalidExtraOrdinate_ThrowsFes20ParseException(string lower, string upper)
    {
        var xml = $"""
            <fes:Filter {FesNamespaces}>
              <fes:BBOX>
                <gml:Envelope srsName="CRS:84">
                  <gml:lowerCorner>{lower}</gml:lowerCorner>
                  <gml:upperCorner>{upper}</gml:upperCorner>
                </gml:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(xml);

        act.Should().Throw<Fes20ParseException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Fes20Parser_NonPositiveDefaultSrid_ThrowsFes20ParseException(int defaultSrid)
    {
        var element = XElement.Parse($"""
            <fes:Filter {FesNamespaces}>
              <fes:BBOX>
                <gml:Envelope>
                  <gml:lowerCorner>0 0</gml:lowerCorner>
                  <gml:upperCorner>1 1</gml:upperCorner>
                </gml:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """);

        var act = () => Fes20Parser.ParseFilter(element, defaultSrid);

        act.Should().Throw<Fes20ParseException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("substring(name) eq 'a'")]
    [InlineData("concat(a) eq 'a'")]
    [InlineData("now(1) eq 2020-01-01T00:00:00Z")]
    [InlineData("tolower(a, b) eq 'x'")]
    [InlineData("geo.length(g, g) gt 10")]
    public void ODataFilterParser_InvalidFunctionArgCount_ThrowsODataFilterParseException(string filter)
    {
        var parser = new ODataFilterParser();

        var act = () => parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ODataFilterParser_FunctionArgListOverCap_ThrowsODataFilterParseException()
    {
        var parser = new ODataFilterParser();
        var filter = "concat(" + string.Join(",", Enumerable.Repeat("'a'", FilterParserGuard.MaxInListSize + 1)) + ") eq 'a'";

        var act = () => parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Cql2Lexer_QuotedIdentifierExceedingMaxLength_ThrowsArgumentException()
    {
        var input = "\"" + new string('a', FilterParserGuard.MaxIdentifierLength + 10) + "\"";
        var lexer = new Cql2Lexer(input);

        var act = () => lexer.Tokenize();

        act.Should().Throw<ArgumentException>()
            .WithMessage("*maximum identifier length*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamingGeoJsonReader_LoneSurrogateInProperty_YieldsUnreadableFeature()
    {
        const string json = """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":null,"properties":{"a":"\ud800"}}]}""";
        var reader = new StreamingGeoJsonReader();
        var features = new List<NetTopologySuite.Features.IFeature>();

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        await foreach (var feature in reader.ReadFeaturesAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        features.Should().ContainSingle();
        features[0].Should().BeOfType<UnreadableSourceFeature>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void WkbGeometryScanner_EmptyPointWithInfiniteZ_FlagsHasNonFiniteCoordinate()
    {
        var wkb = BuildWkbHeader(1, 1001)
            .Concat(BitConverter.GetBytes(double.NaN))
            .Concat(BitConverter.GetBytes(double.NaN))
            .Concat(BitConverter.GetBytes(double.PositiveInfinity))
            .ToArray();

        var scanner = new WkbGeometryScanner(wkb);
        var outcome = scanner.ScanRoot();

        outcome.Should().Be(WkbScanOutcome.Empty);
        scanner.State.HasNonFiniteCoordinate.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void WkbGeometryScanner_EmptyPointWithNaNZ_DoesNotFlagHasNonFiniteCoordinate()
    {
        var wkb = BuildWkbHeader(1, 1001)
            .Concat(BitConverter.GetBytes(double.NaN))
            .Concat(BitConverter.GetBytes(double.NaN))
            .Concat(BitConverter.GetBytes(double.NaN))
            .ToArray();

        var scanner = new WkbGeometryScanner(wkb);
        var outcome = scanner.ScanRoot();

        outcome.Should().Be(WkbScanOutcome.Empty);
        scanner.State.HasNonFiniteCoordinate.Should().BeFalse();
    }

    private static byte[] BuildWkbHeader(byte byteOrder, uint type)
    {
        var buf = new byte[5];
        buf[0] = byteOrder;
        if (byteOrder == 1)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1), type);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(1), type);
        }

        return buf;
    }
}

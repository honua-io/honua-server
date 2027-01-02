// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Queries.Filters.Fes20;

public sealed class Fes20ParserTests
{
    [UnitTest]
    public void ParseFilter_WithDocumentTypeDeclaration_ThrowsParseException()
    {
        const string filterXml = """
            <!DOCTYPE filter [
              <!ENTITY xxe "boom">
            ]>
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>name</fes:ValueReference>
                <fes:Literal>&xxe;</fes:Literal>
              </fes:PropertyIsEqualTo>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>();
    }

    [UnitTest]
    public void ParseFilter_WithInvalidPosListNumber_ThrowsParseException()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:LineString>
                  <gml:posList>0 0 bad 1</gml:posList>
                </gml:LineString>
              </fes:Intersects>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage("*invalid numeric ordinates*");
    }

    [UnitTest]
    public void ParseFilter_WithNestedLogicalExpressionsBeyondLimit_ThrowsParseException()
    {
        var nested = string.Concat(Enumerable.Repeat("<fes:Not>", FilterParserGuard.MaxExpressionDepth + 1)) +
            "<fes:PropertyIsEqualTo><fes:ValueReference>name</fes:ValueReference><fes:Literal>deep</fes:Literal></fes:PropertyIsEqualTo>" +
            string.Concat(Enumerable.Repeat("</fes:Not>", FilterParserGuard.MaxExpressionDepth + 1));
        var filterXml = @"<fes:Filter xmlns:fes=""http://www.opengis.net/fes/2.0"">" + nested + @"</fes:Filter>";

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("And")]
    [InlineData("Or")]
    public void ParseFilter_FlatLogicalOperatorBeyondOperandLimit_ThrowsParseException(string element)
    {
        var act = () => Fes20Parser.ParseFilter(FlatLogicalFilter(element, FilterParserGuard.MaxExpressionDepth + 1));

        act.Should().Throw<Fes20ParseException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    [UnitTest]
    public void ParseFilter_FlatLogicalOperatorWithinDepthLimit_ReturnsLeftDeepChain()
    {
        // N comparison operands fold into a tree of depth N + 1.
        var result = Fes20Parser.ParseFilter(FlatLogicalFilter("And", FilterParserGuard.MaxExpressionDepth - 1));

        result.Should().BeOfType<BinaryExpression>().Which.Operator.Should().Be(BinaryOperator.And);
    }

    [UnitTest]
    public void ParseFilter_FlatLogicalOperatorUnderNegationsBeyondDepthLimit_ThrowsParseException()
    {
        // Operand count and XML nesting are each within their limits; the folded tree is not.
        const int negations = 10;
        var inner = FlatLogicalBody("And", FilterParserGuard.MaxExpressionDepth - negations);
        var filterXml = @"<fes:Filter xmlns:fes=""http://www.opengis.net/fes/2.0"">" +
            string.Concat(Enumerable.Repeat("<fes:Not>", negations)) +
            inner +
            string.Concat(Enumerable.Repeat("</fes:Not>", negations)) +
            "</fes:Filter>";

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    public static TheoryData<string> ValueReferencesBeyondLengthLimit
    {
        get
        {
            var name = new string('a', FilterParserGuard.MaxIdentifierLength + 1);
            return new TheoryData<string>
            {
                $"<fes:PropertyIsEqualTo><fes:ValueReference>{name}</fes:ValueReference><fes:Literal>a</fes:Literal></fes:PropertyIsEqualTo>",
                $"<fes:BBOX><fes:ValueReference>{name}</fes:ValueReference>{GmlEnvelope}</fes:BBOX>",
                $"<fes:Intersects><fes:ValueReference>{name}</fes:ValueReference>{GmlEnvelope}</fes:Intersects>",
                $"<fes:DWithin><fes:ValueReference>{name}</fes:ValueReference>{GmlEnvelope}<fes:Distance uom=\"m\">1</fes:Distance></fes:DWithin>",
                $"<fes:Beyond><fes:ValueReference>{name}</fes:ValueReference>{GmlEnvelope}<fes:Distance uom=\"m\">1</fes:Distance></fes:Beyond>",
                $"<fes:After><fes:ValueReference>{name}</fes:ValueReference><gml:TimeInstant xmlns:gml=\"http://www.opengis.net/gml/3.2\"><gml:timePosition>2024-01-01T00:00:00Z</gml:timePosition></gml:TimeInstant></fes:After>"
            };
        }
    }

    [UnitTheory]
    [MemberData(nameof(ValueReferencesBeyondLengthLimit))]
    public void ParseFilter_ValueReferenceBeyondLengthLimit_ThrowsParseException(string predicate)
    {
        var act = () => Fes20Parser.ParseFilter(WrapFilter(predicate));

        act.Should().Throw<Fes20ParseException>()
            .WithMessage($"*maximum identifier length of {FilterParserGuard.MaxIdentifierLength}*");
    }

    public static TheoryData<string> TextValuesBeyondLengthLimit
    {
        get
        {
            var text = new string('a', FilterParserGuard.MaxStringLiteralLength + 1);
            return new TheoryData<string>
            {
                $"<fes:PropertyIsEqualTo><fes:ValueReference>name</fes:ValueReference><fes:Literal>{text}</fes:Literal></fes:PropertyIsEqualTo>",
                $"<fes:PropertyIsLike wildCard=\"*\" singleChar=\"?\" escapeChar=\"!\"><fes:ValueReference>name</fes:ValueReference><fes:Literal>{text}</fes:Literal></fes:PropertyIsLike>",
                $"<fes:ResourceId rid=\"{text}\"/>"
            };
        }
    }

    [UnitTheory]
    [MemberData(nameof(TextValuesBeyondLengthLimit))]
    public void ParseFilter_TextValueBeyondLengthLimit_ThrowsParseException(string predicate)
    {
        var act = () => Fes20Parser.ParseFilter(WrapFilter(predicate));

        act.Should().Throw<Fes20ParseException>()
            .WithMessage($"*maximum string literal length of {FilterParserGuard.MaxStringLiteralLength}*");
    }

    [UnitTest]
    public void ParseFilter_ValueReferenceAndLiteralAtLengthLimits_Parses()
    {
        var name = new string('a', FilterParserGuard.MaxIdentifierLength);
        var text = new string('b', FilterParserGuard.MaxStringLiteralLength);

        var result = Fes20Parser.ParseFilter(WrapFilter(
            $"<fes:PropertyIsEqualTo><fes:ValueReference>{name}</fes:ValueReference><fes:Literal>{text}</fes:Literal></fes:PropertyIsEqualTo>"));

        var comparison = result.Should().BeOfType<BinaryExpression>().Subject;
        comparison.Left.Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be(name);
        comparison.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(text);
    }

    private const string GmlEnvelope =
        @"<gml:Envelope xmlns:gml=""http://www.opengis.net/gml/3.2"" srsName=""EPSG:4326""><gml:lowerCorner>0 0</gml:lowerCorner><gml:upperCorner>1 1</gml:upperCorner></gml:Envelope>";

    private static string WrapFilter(string predicate)
        => @"<fes:Filter xmlns:fes=""http://www.opengis.net/fes/2.0"">" + predicate + "</fes:Filter>";

    private static string FlatLogicalFilter(string element, int operandCount)
        => @"<fes:Filter xmlns:fes=""http://www.opengis.net/fes/2.0"">" + FlatLogicalBody(element, operandCount) + "</fes:Filter>";

    private static string FlatLogicalBody(string element, int operandCount)
        => $"<fes:{element}>" +
           string.Concat(Enumerable.Repeat(
               "<fes:PropertyIsEqualTo><fes:ValueReference>name</fes:ValueReference><fes:Literal>a</fes:Literal></fes:PropertyIsEqualTo>",
               operandCount)) +
           $"</fes:{element}>";

    [UnitTest]
    public void ParseFilter_PropertyIsLikeWithEscapeCharAndMatchCaseFalse_ReturnsLowerLikeExpression()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsLike wildCard="*" singleChar="?" escapeChar="!" matchCase="false">
                <fes:ValueReference>name</fes:ValueReference>
                <fes:Literal>A!%B_C*?</fes:Literal>
              </fes:PropertyIsLike>
            </fes:Filter>
            """;

        var result = Fes20Parser.ParseFilter(filterXml);

        var binary = result.Should().BeOfType<BinaryExpression>().Subject;
        binary.Operator.Should().Be(BinaryOperator.Like);

        var left = binary.Left.Should().BeOfType<FunctionCall>().Subject;
        left.FunctionName.Should().Be("LOWER");
        left.Arguments.Should().ContainSingle();
        left.Arguments[0].Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be("name");

        var right = binary.Right.Should().BeOfType<Literal>().Subject;
        right.Type.Should().Be(LiteralType.Text);
        right.Value.Should().Be(@"a\%b\_c%_");
    }

    [UnitTest]
    public void ParseFilter_EnvelopeWithoutSrsName_DefaultsToProvidedLayerSrid()
    {
        // Geometry without an srsName must default to the queried feature type's CRS
        // (passed by the WFS handler), not an unconditional EPSG:4326 assumption.
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <fes:Envelope>
                  <fes:lowerCorner>400000 4500000</fes:lowerCorner>
                  <fes:upperCorner>500000 4600000</fes:upperCorner>
                </fes:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var result = Fes20Parser.ParseFilter(filterXml, defaultSrid: 25831);

        var spatial = result.Should().BeOfType<SpatialPredicate>().Subject;
        spatial.Right.Should().BeOfType<GeometryLiteral>().Which.Srid.Should().Be(25831);
    }

    [UnitTest]
    public void ParseFilter_EnvelopeWithoutSrsName_NoDefault_UsesWgs84()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <fes:Envelope>
                  <fes:lowerCorner>-10 -10</fes:lowerCorner>
                  <fes:upperCorner>10 10</fes:upperCorner>
                </fes:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var result = Fes20Parser.ParseFilter(filterXml);

        result.Should().BeOfType<SpatialPredicate>()
            .Which.Right.Should().BeOfType<GeometryLiteral>().Which.Srid.Should().Be(4326);
    }

    [UnitTest]
    public void ParseFilter_EnvelopeWithVersionedEpsgUrn_ParsesTrailingCode()
    {
        // The versioned OGC URN form (urn:ogc:def:crs:EPSG:<version>:<code>) must resolve
        // to the trailing EPSG code rather than silently falling back to 4326.
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <fes:Envelope srsName="urn:ogc:def:crs:EPSG:6.9:25831">
                  <fes:lowerCorner>400000 4500000</fes:lowerCorner>
                  <fes:upperCorner>500000 4600000</fes:upperCorner>
                </fes:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var result = Fes20Parser.ParseFilter(filterXml);

        result.Should().BeOfType<SpatialPredicate>()
            .Which.Right.Should().BeOfType<GeometryLiteral>().Which.Srid.Should().Be(25831);
    }

    [UnitTheory]
    [InlineData("srsName=\"urn:ogc:def:crs:EPSG::3851\"", 4326)]
    [InlineData("srsName=\"EPSG:4152\"", 3857)]
    [InlineData("", 3851)]
    public void ParseFilter_EnvelopeInNorthingFirstCrs_ReadsTheNorthingFirst(string srsName, int defaultSrid)
    {
        var filterXml = $"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <fes:Envelope {srsName}>
                  <fes:lowerCorner>41 71</fes:lowerCorner>
                  <fes:upperCorner>42 72</fes:upperCorner>
                </fes:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var literal = Fes20Parser.ParseFilter(filterXml, defaultSrid).Should().BeOfType<SpatialPredicate>()
            .Which.Right.Should().BeOfType<GeometryLiteral>().Subject;

        new NetTopologySuite.IO.WKBReader().Read(literal.Wkb).EnvelopeInternal
            .Should().Be(new NetTopologySuite.Geometries.Envelope(71, 72, 41, 42));
    }

    [UnitTest]
    public void ParseFilter_EnvelopeWithUnparseableSrsName_ThrowsParseException()
    {
        // A present but unrecognized srsName is an error, not a silent 4326 fallback.
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <fes:Envelope srsName="not-a-crs">
                  <fes:lowerCorner>-10 -10</fes:lowerCorner>
                  <fes:upperCorner>10 10</fes:upperCorner>
                </fes:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage("*srsName*");
    }

    [UnitTest]
    public void ParseFilter_DWithin_ReturnsSpatialDistancePredicate()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:DWithin>
                <fes:ValueReference>geom</fes:ValueReference>
                <fes:Envelope srsName="CRS84">
                  <fes:lowerCorner>-157.9 21.3</fes:lowerCorner>
                  <fes:upperCorner>-157.8 21.4</fes:upperCorner>
                </fes:Envelope>
                <fes:Distance uom="m">25.5</fes:Distance>
              </fes:DWithin>
            </fes:Filter>
            """;

        var result = Fes20Parser.ParseFilter(filterXml);

        var spatial = result.Should().BeOfType<SpatialDistancePredicate>().Subject;
        spatial.Operator.Should().Be(SpatialOperator.DWithin);
        spatial.Left.Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be("geom");
        spatial.Right.Should().BeOfType<GeometryLiteral>();
        spatial.Distance.Should().BeOfType<Literal>().Which.Value.Should().Be(25.5);
    }

    [UnitTest]
    public void ParseFilter_Fes20TemporalOperatorNames_MapToRuntimeOperators()
    {
        var cases = new Dictionary<string, TemporalOperator>
        {
            ["Begins"] = TemporalOperator.Starts,
            ["BegunBy"] = TemporalOperator.StartedBy,
            ["TContains"] = TemporalOperator.Contains,
            ["TEquals"] = TemporalOperator.Equals,
            ["TOverlaps"] = TemporalOperator.Overlaps,
            ["EndedBy"] = TemporalOperator.FinishedBy,
            ["Ends"] = TemporalOperator.Finishes,
            ["AnyInteracts"] = TemporalOperator.Intersects
        };

        foreach (var (operatorName, expected) in cases)
        {
            var filterXml = $$"""
                <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
                  <fes:{{operatorName}}>
                    <fes:ValueReference>timestamp</fes:ValueReference>
                    <gml:TimePeriod>
                      <gml:beginPosition>2024-02-01T07:00:00Z</gml:beginPosition>
                      <gml:endPosition>2024-02-02T07:00:00Z</gml:endPosition>
                    </gml:TimePeriod>
                  </fes:{{operatorName}}>
                </fes:Filter>
                """;

            var result = Fes20Parser.ParseFilter(filterXml);

            result.Should().BeOfType<TemporalPredicate>()
                .Which.Operator.Should().Be(expected);
        }
    }

    [UnitTest]
    public void ParseFilter_AfterTimePeriodWithUtcZ_ReturnsDateTimeIntervalLiteral()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:After>
                <fes:ValueReference>timestamp</fes:ValueReference>
                <gml:TimePeriod>
                  <gml:beginPosition>2024-02-01T07:00:00Z</gml:beginPosition>
                  <gml:endPosition>2024-03-01T06:00:00Z</gml:endPosition>
                </gml:TimePeriod>
              </fes:After>
            </fes:Filter>
            """;

        var result = Fes20Parser.ParseFilter(filterXml);

        var temporal = result.Should().BeOfType<TemporalPredicate>().Subject;
        temporal.Operator.Should().Be(TemporalOperator.After);
        temporal.Left.Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be("timestamp");

        var interval = temporal.Right.Should().BeOfType<IntervalLiteral>().Subject;
        interval.Start.Should().NotBeNull();
        var start = interval.Start!;
        start.Type.Should().Be(LiteralType.DateTime);
        start.Value.Should().Be(new DateTimeOffset(2024, 2, 1, 7, 0, 0, TimeSpan.Zero));

        interval.End.Should().NotBeNull();
        var end = interval.End!;
        end.Type.Should().Be(LiteralType.DateTime);
        end.Value.Should().Be(new DateTimeOffset(2024, 3, 1, 6, 0, 0, TimeSpan.Zero));
    }

    [UnitTest]
    public void ParseFilter_BboxWithDatelineCrossing_ReturnsMultiPolygonGeometry()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Envelope srsName="CRS84">
                  <gml:lowerCorner>170 -10</gml:lowerCorner>
                  <gml:upperCorner>-170 10</gml:upperCorner>
                </gml:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var result = Fes20Parser.ParseFilter(filterXml);

        var spatial = result.Should().BeOfType<SpatialPredicate>().Subject;
        var geometry = spatial.Right.Should().BeOfType<GeometryLiteral>().Subject;

        var parsed = new WKBReader().Read(geometry.Wkb);
        parsed.Should().BeOfType<MultiPolygon>();
        ((MultiPolygon)parsed).NumGeometries.Should().Be(2);
    }

    [UnitTest]
    public void ParseFilter_BboxWithProjectedCrsAndInvertedX_ThrowsParseException()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Envelope srsName="EPSG:3857">
                  <gml:lowerCorner>10 -10</gml:lowerCorner>
                  <gml:upperCorner>-10 10</gml:upperCorner>
                </gml:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage("*Invalid envelope coordinates*");
    }

    [UnitTest]
    public void ParseFilter_BboxWithGeographicCrsAndOutOfRangeCoordinates_ThrowsParseException()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Envelope srsName="EPSG:4326">
                  <gml:lowerCorner>200 -10</gml:lowerCorner>
                  <gml:upperCorner>210 10</gml:upperCorner>
                </gml:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage("*Invalid envelope coordinates*");
    }

    [UnitTest]
    public void ParseFilter_EmptyLowerBoundary_ThrowsParseException()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsBetween>
                <fes:ValueReference>population</fes:ValueReference>
                <fes:LowerBoundary/>
                <fes:UpperBoundary>
                  <fes:Literal>1000</fes:Literal>
                </fes:UpperBoundary>
              </fes:PropertyIsBetween>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage("*LowerBoundary*");
    }

    [UnitTest]
    public void ParseFilter_EmptyUpperBoundary_ThrowsParseException()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsBetween>
                <fes:ValueReference>population</fes:ValueReference>
                <fes:LowerBoundary>
                  <fes:Literal>100</fes:Literal>
                </fes:LowerBoundary>
                <fes:UpperBoundary/>
              </fes:PropertyIsBetween>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage("*UpperBoundary*");
    }

    [UnitTest]
    public void ParseFilter_InvalidTypedLiteral_ThrowsParseException()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>count</fes:ValueReference>
                <fes:Literal type="xs:integer">not_a_number</fes:Literal>
              </fes:PropertyIsEqualTo>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .WithMessage("*Cannot parse literal*");
    }

    [UnitTest]
    public void ParseFilter_DateTimeLiteral_PreservesDateTimeOffset()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>timestamp</fes:ValueReference>
                <fes:Literal type="xs:dateTime">2024-02-16T10:00:00-05:00</fes:Literal>
              </fes:PropertyIsEqualTo>
            </fes:Filter>
            """;

        var result = Fes20Parser.ParseFilter(filterXml);

        var binary = result.Should().BeOfType<BinaryExpression>().Subject;
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.DateTime);
        literal.Value.Should().BeOfType<DateTimeOffset>()
            .Which.Should().Be(new DateTimeOffset(2024, 2, 16, 10, 0, 0, TimeSpan.FromHours(-5)));
    }

    [UnitTest]
    public void ParseFilter_UnsupportedOperator_ClientReasonNamesTheOperator()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsSimilarTo>
                <fes:ValueReference>name</fes:ValueReference>
                <fes:Literal>value-not-reported</fes:Literal>
              </fes:PropertyIsSimilarTo>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .Which.ClientReason.Should().Be("Unsupported filter operator 'PropertyIsSimilarTo'.");
    }

    [UnitTest]
    public void ParseFilter_UnexpectedRootNamespace_ClientReasonNamesExpectedNamespaceOnly()
    {
        const string filterXml = """
            <Filter xmlns="http://example.invalid/root-namespace-not-reported">
              <PropertyIsEqualTo><ValueReference>name</ValueReference><Literal>A</Literal></PropertyIsEqualTo>
            </Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        var reason = act.Should().Throw<Fes20ParseException>().Which.ClientReason;
        reason.Should().Contain("http://www.opengis.net/fes/2.0");
        reason.Should().NotContain("root-namespace-not-reported");
    }

    [UnitTest]
    public void ParseFilter_MalformedXml_ClientReasonDoesNotQuoteTheInput()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0"><fes:PropertyIsEqualTo>value-not-reported
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        var exception = act.Should().Throw<Fes20ParseException>().Which;
        exception.ClientReason.Should().Be("Filter is not well-formed XML.");
        exception.Message.Should().StartWith("Invalid filter XML:");
    }

    [UnitTest]
    public void ParseFilter_OverlongOperatorName_ClientReasonIsBounded()
    {
        var operatorName = "Op" + new string('x', 500);
        var filterXml =
            $"<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:{operatorName}/></fes:Filter>";

        var act = () => Fes20Parser.ParseFilter(filterXml);

        var reason = act.Should().Throw<Fes20ParseException>().Which.ClientReason;
        reason.Should().NotBeNull();
        reason!.Should().NotContain(operatorName);
        reason.Length.Should().BeLessThan(Fes20Parser.MaxReportedNameLength + 40);
    }

    [UnitTest]
    public void ParseFilter_UnrecognisedSrsName_ClientReasonDoesNotQuoteTheValue()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:BBOX>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Envelope srsName="urn:value-not-reported">
                  <gml:lowerCorner>0 0</gml:lowerCorner>
                  <gml:upperCorner>1 1</gml:upperCorner>
                </gml:Envelope>
              </fes:BBOX>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        var exception = act.Should().Throw<Fes20ParseException>().Which;
        exception.ClientReason.Should().NotBeNull();
        exception.ClientReason.Should().NotContain("value-not-reported");
    }

    [UnitTest]
    public void ParseFilter_NestingBeyondDepthLimit_ClientReasonNamesTheLimit()
    {
        var nested = string.Concat(Enumerable.Repeat("<fes:Not>", FilterParserGuard.MaxExpressionDepth + 1)) +
            "<fes:PropertyIsNull><fes:ValueReference>name</fes:ValueReference></fes:PropertyIsNull>" +
            string.Concat(Enumerable.Repeat("</fes:Not>", FilterParserGuard.MaxExpressionDepth + 1));
        var filterXml = $"<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\">{nested}</fes:Filter>";

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>()
            .Which.ClientReason.Should().Contain($"maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}");
    }

    [UnitTest]
    public void ParseFilter_UnparseableTypedLiteral_ClientReasonDoesNotQuoteTheValue()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>count</fes:ValueReference>
                <fes:Literal type="xs:int">value-not-reported</fes:Literal>
              </fes:PropertyIsEqualTo>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        var exception = act.Should().Throw<Fes20ParseException>().Which;
        exception.ClientReason.Should().NotBeNull();
        exception.ClientReason.Should().Contain("xs:int");
        exception.ClientReason.Should().NotContain("value-not-reported");
    }

    [UnitTest]
    public void ParseFilter_DistanceWithUom_FlagsTheNormalisedMetres()
    {
        // 20 m must reach a projected-foot layer as metres, not as a bare
        // number that a planar translator reads as 20 native feet.
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Beyond>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Point srsName="urn:ogc:def:crs:EPSG::2264"><gml:pos>2000000 700000</gml:pos></gml:Point>
                <fes:Distance uom="ft">65.6</fes:Distance>
              </fes:Beyond>
            </fes:Filter>
            """;

        var spatial = Fes20Parser.ParseFilter(filterXml, 2264).Should().BeOfType<SpatialDistancePredicate>().Subject;

        spatial.DistanceInMeters.Should().BeTrue();
        ((double)spatial.Distance.Should().BeOfType<Literal>().Subject.Value!).Should().BeApproximately(65.6 * 0.3048, 1e-9);
    }

    [UnitTest]
    public void ParseFilter_DistanceWithoutUom_KeepsTheRawNativeValue()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:DWithin>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Point srsName="urn:ogc:def:crs:EPSG::2264"><gml:pos>2000000 700000</gml:pos></gml:Point>
                <fes:Distance>20</fes:Distance>
              </fes:DWithin>
            </fes:Filter>
            """;

        var spatial = Fes20Parser.ParseFilter(filterXml, 2264).Should().BeOfType<SpatialDistancePredicate>().Subject;

        spatial.DistanceInMeters.Should().BeFalse();
        spatial.Distance.Should().BeOfType<Literal>().Which.Value.Should().Be(20d);
    }

    [UnitTest]
    public void ParseFilter_ThreeDimensionalPosList_HonoursTheStrideAndKeepsXy()
    {
        // With srsDimension 3, the lat/lon/h triples (0 0 5) and (0 10 5) describe the
        // equator from lon 0 to lon 10. Reading them as pairs yields (0,0) (0,5) (5,10), a line
        // that misses the point (5, 0).
        var posList = ParseLine("""
            <gml:LineString srsName="urn:ogc:def:crs:EPSG::4979" srsDimension="3">
              <gml:posList srsDimension="3">0 0 5 0 10 5</gml:posList>
            </gml:LineString>
            """);
        var positions = ParseLine("""
            <gml:LineString srsName="urn:ogc:def:crs:EPSG::4979" srsDimension="3">
              <gml:pos>0 0 5</gml:pos>
              <gml:pos>0 10 5</gml:pos>
            </gml:LineString>
            """);

        posList.Coordinates.Select(c => (c.X, c.Y)).Should().Equal((0d, 0d), (10d, 0d));
        positions.Coordinates.Select(c => (c.X, c.Y)).Should().Equal((0d, 0d), (10d, 0d));
        posList.Intersects(new Point(5, 0)).Should().BeTrue();
    }

    [UnitTest]
    public void ParseFilter_SrsDimensionOnTheGeometry_AppliesToNestedPosLists()
    {
        var line = ParseLine("""
            <gml:LineString srsName="urn:ogc:def:crs:EPSG::4979" srsDimension="3">
              <gml:posList>0 0 5 0 10 5</gml:posList>
            </gml:LineString>
            """);

        line.Coordinates.Select(c => (c.X, c.Y)).Should().Equal((0d, 0d), (10d, 0d));
    }

    [UnitTest]
    public void ParseFilter_PolygonWithThreeDimensionalRing_HonoursTheStride()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Polygon srsName="urn:ogc:def:crs:EPSG::4979">
                  <gml:exterior><gml:LinearRing>
                    <gml:posList srsDimension="3">0 0 1 0 10 1 10 10 1 10 0 1 0 0 1</gml:posList>
                  </gml:LinearRing></gml:exterior>
                </gml:Polygon>
              </fes:Intersects>
            </fes:Filter>
            """;

        var polygon = ParseGeometry(filterXml).Should().BeOfType<Polygon>().Subject;

        polygon.ExteriorRing.Coordinates.Select(c => (c.X, c.Y))
            .Should().Equal((0d, 0d), (10d, 0d), (10d, 10d), (0d, 10d), (0d, 0d));
    }

    [UnitTheory]
    [InlineData("1", "0 0 0 10")]
    [InlineData("4", "0 0 5 7 0 10 5 7")]
    [InlineData("abc", "0 0 0 10")]
    public void ParseFilter_UnsupportedSrsDimension_ThrowsParseException(string dimension, string ordinates)
    {
        var filterXml = $"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:LineString srsName="urn:ogc:def:crs:EPSG::4326">
                  <gml:posList srsDimension="{dimension}">{ordinates}</gml:posList>
                </gml:LineString>
              </fes:Intersects>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>().WithMessage("*srsDimension*");
    }

    [UnitTheory]
    [InlineData("CRS:84")]
    [InlineData("urn:ogc:def:crs:OGC:2:84")]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84")]
    public void ParseFilter_Crs84Spellings_ResolveToWgs84EastNorth(string srsName)
    {
        var filterXml = $"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Point srsName="{srsName}"><gml:pos>-122.4 37.8</gml:pos></gml:Point>
              </fes:Intersects>
            </fes:Filter>
            """;

        var spatial = Fes20Parser.ParseFilter(filterXml).Should().BeOfType<SpatialPredicate>().Subject;
        var literal = spatial.Right.Should().BeOfType<GeometryLiteral>().Subject;
        literal.Srid.Should().Be(4326);
        var point = new WKBReader().Read(literal.Wkb).Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-122.4, 1e-9);
        point.Y.Should().BeApproximately(37.8, 1e-9);
    }

    [UnitTest]
    public void ParseFilter_PosListNotAMultipleOfTheDimension_ThrowsParseException()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:LineString srsName="urn:ogc:def:crs:EPSG::4979">
                  <gml:posList srsDimension="3">0 0 5 0 10 5 1 1</gml:posList>
                </gml:LineString>
              </fes:Intersects>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>().WithMessage("*multiple of srsDimension*");
    }

    [UnitTest]
    public void ParseFilter_PosOrdinateCountDisagreesWithSrsDimension_ThrowsParseException()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Point srsName="urn:ogc:def:crs:EPSG::4979" srsDimension="3"><gml:pos>0 5</gml:pos></gml:Point>
              </fes:Intersects>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>().WithMessage("*srsDimension*");
    }

    [UnitTheory]
    [InlineData("EPSG:0")]
    [InlineData("EPSG:-4326")]
    [InlineData("urn:ogc:def:crs:EPSG::0")]
    [InlineData("urn:ogc:def:crs:EPSG::-4326")]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/0")]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/-4326")]
    public void ParseFilter_NonPositiveSrsName_ThrowsParseException(string srsName)
    {
        var filterXml = $"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                <gml:Point srsName="{srsName}"><gml:pos>0 5</gml:pos></gml:Point>
              </fes:Intersects>
            </fes:Filter>
            """;

        var act = () => Fes20Parser.ParseFilter(filterXml);

        act.Should().Throw<Fes20ParseException>().WithMessage("*srsName*");
    }

    [UnitTheory]
    [InlineData("<fes:Literal></fes:Literal>")]
    [InlineData("<fes:Literal/>")]
    [InlineData("""<fes:Literal type="xs:string"/>""")]
    public void ParseFilter_EmptyLiteral_ComparesWithEmptyText(string literalXml)
    {
        var filter = Fes20Parser.ParseFilter($"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsNotEqualTo>
                <fes:ValueReference>name</fes:ValueReference>
                {literalXml}
              </fes:PropertyIsNotEqualTo>
            </fes:Filter>
            """);

        filter.Should().BeOfType<BinaryExpression>().Which.Right.Should().Be(new Literal(string.Empty, LiteralType.Text));
    }

    [UnitTest]
    public void ParseFilter_EmptyNumericLiteral_ThrowsParseException()
    {
        var act = () => Fes20Parser.ParseFilter("""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>population</fes:ValueReference>
                <fes:Literal type="xs:int"/>
              </fes:PropertyIsEqualTo>
            </fes:Filter>
            """);

        act.Should().Throw<Fes20ParseException>();
    }

    [UnitTheory]
    [InlineData("<parcelRow xmlns='urn:example:features'/>", "got {urn:example:features}parcelRow")]
    [InlineData("<parcelRow/>", "got parcelRow")]
    public void ParseFilter_UnknownRootElement_ReportsTheNameTheDocumentWrote(string xml, string expected)
    {
        var act = () => Fes20Parser.ParseFilter(xml);

        act.Should().Throw<Fes20ParseException>().Which.Message.Should().EndWith(expected);
    }

    [UnitTest]
    public void ParseFilter_ExceedingMaxFilterTextLength_ReportsTheLimit()
    {
        var padding = new string(' ', FilterParserGuard.MaxFilterTextLength);
        var xml = $"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>name</fes:ValueReference>
                <fes:Literal>a</fes:Literal>
              </fes:PropertyIsEqualTo>
            </fes:Filter>{padding}
            """;

        var act = () => Fes20Parser.ParseFilter(xml);

        act.Should().Throw<Fes20ParseException>()
            .Which.Message.Should().Contain(FilterParserGuard.MaxFilterTextLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [UnitTheory]
    [InlineData("<fes:PropertyIsEqualTo><fes:ValueReference>status</fes:ValueReference><fes:Literal>closed</fes:Literal></fes:PropertyIsEqualTo><fes:PropertyIsLessThan><fes:ValueReference>year</fes:ValueReference><fes:Literal>2000</fes:Literal></fes:PropertyIsLessThan>", "Filter")]
    [InlineData("<fes:ResourceId rid=\"layer.1\"/><fes:PropertyIsEqualTo><fes:ValueReference>status</fes:ValueReference><fes:Literal>closed</fes:Literal></fes:PropertyIsEqualTo>", "Filter")]
    [InlineData("<fes:Not><fes:PropertyIsEqualTo><fes:ValueReference>status</fes:ValueReference><fes:Literal>closed</fes:Literal></fes:PropertyIsEqualTo><fes:PropertyIsLessThan><fes:ValueReference>year</fes:ValueReference><fes:Literal>2000</fes:Literal></fes:PropertyIsLessThan></fes:Not>", "Not")]
    [InlineData("<fes:PropertyIsNull><fes:ValueReference>first_name</fes:ValueReference><fes:ValueReference>last_name</fes:ValueReference></fes:PropertyIsNull>", "PropertyIsNull")]
    [InlineData("<fes:PropertyIsBetween><fes:ValueReference>year</fes:ValueReference><fes:LowerBoundary><fes:Literal>1990</fes:Literal></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>2000</fes:Literal></fes:UpperBoundary><fes:PropertyIsEqualTo><fes:ValueReference>status</fes:ValueReference><fes:Literal>closed</fes:Literal></fes:PropertyIsEqualTo></fes:PropertyIsBetween>", "PropertyIsBetween")]
    [InlineData("<fes:PropertyIsBetween><fes:ValueReference>year</fes:ValueReference><fes:LowerBoundary><fes:Literal>1990</fes:Literal></fes:LowerBoundary><fes:LowerBoundary><fes:Literal>1995</fes:Literal></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>2000</fes:Literal></fes:UpperBoundary></fes:PropertyIsBetween>", "PropertyIsBetween")]
    [InlineData("<fes:PropertyIsBetween><fes:ValueReference>year</fes:ValueReference><fes:LowerBoundary><fes:Literal>1990</fes:Literal><fes:Literal>1995</fes:Literal></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>2000</fes:Literal></fes:UpperBoundary></fes:PropertyIsBetween>", "LowerBoundary")]
    [InlineData("<fes:PropertyIsBetween><fes:ValueReference>year</fes:ValueReference><fes:LowerBoundary><fes:Literal>1990</fes:Literal></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>2000</fes:Literal><fes:Literal>2010</fes:Literal></fes:UpperBoundary></fes:PropertyIsBetween>", "UpperBoundary")]
    public void ParseFilter_MultipleChildPredicates_ThrowsReportableParseException(string innerXml, string expectedElement)
    {
        var filterXml = $"<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\">{innerXml}</fes:Filter>";

        var act = () => Fes20Parser.ParseFilter(filterXml);

        var reason = act.Should().Throw<Fes20ParseException>().Which.ClientReason;
        reason.Should().Contain(expectedElement);
        reason.Should().Contain("exactly 1");
    }

    [UnitTest]
    public void ParseFilter_MultipleResourceIdChildrenUnderFilter_CombinesWithOr()
    {
        const string filterXml = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:ResourceId rid="layer.1"/>
              <fes:ResourceId rid="layer.2"/>
              <fes:ResourceId rid="layer.3"/>
            </fes:Filter>
            """;

        var outerOr = Fes20Parser.ParseFilter(filterXml).Should().BeOfType<BinaryExpression>().Subject;
        outerOr.Operator.Should().Be(BinaryOperator.Or);
        var innerOr = outerOr.Left.Should().BeOfType<BinaryExpression>().Subject;
        innerOr.Operator.Should().Be(BinaryOperator.Or);
        innerOr.Left.Should().Be(new BinaryExpression(new PropertyReference("id"), BinaryOperator.Equal, new Literal("layer.1", LiteralType.Text)));
        innerOr.Right.Should().Be(new BinaryExpression(new PropertyReference("id"), BinaryOperator.Equal, new Literal("layer.2", LiteralType.Text)));
        outerOr.Right.Should().Be(new BinaryExpression(new PropertyReference("id"), BinaryOperator.Equal, new Literal("layer.3", LiteralType.Text)));
    }

    private static LineString ParseLine(string gmlLineString)
        => ParseGeometry($"""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
              <fes:Intersects>
                <fes:ValueReference>geom</fes:ValueReference>
                {gmlLineString}
              </fes:Intersects>
            </fes:Filter>
            """).Should().BeOfType<LineString>().Subject;

    [UnitTest]
    public void ParseFilter_OffsetLessTemporalValues_ParseAsUtc()
    {
        var dateOnly = Fes20Parser.ParseFilter("""<fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2"><fes:After><fes:ValueReference>d</fes:ValueReference><gml:TimeInstant><gml:timePosition>2026-06-01</gml:timePosition></gml:TimeInstant></fes:After></fes:Filter>""");
        var instant = Fes20Parser.ParseFilter("""<fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2"><fes:After><fes:ValueReference>ts</fes:ValueReference><gml:TimeInstant><gml:timePosition>2026-06-01T12:00:00</gml:timePosition></gml:TimeInstant></fes:After></fes:Filter>""");
        var period = Fes20Parser.ParseFilter("""<fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2"><fes:During><fes:ValueReference>ts</fes:ValueReference><gml:TimePeriod><gml:beginPosition>2026-06-01T00:00:00</gml:beginPosition><gml:endPosition>2026-06-02T00:00:00</gml:endPosition></gml:TimePeriod></fes:During></fes:Filter>""");
        var typedDto = ParseTypedLiteral("xs:dateTime", "2026-06-01T12:00:00").Value.Should().BeOfType<DateTimeOffset>().Subject;
        var instantDto = instant.Should().BeOfType<TemporalPredicate>().Which.Right.Should().BeOfType<Literal>().Which.Value.Should().BeOfType<DateTimeOffset>().Subject;
        var interval = period.Should().BeOfType<TemporalPredicate>().Which.Right.Should().BeOfType<IntervalLiteral>().Subject;
        var (startDto, endDto) = (interval.Start!.Value.Should().BeOfType<DateTimeOffset>().Subject, interval.End!.Value.Should().BeOfType<DateTimeOffset>().Subject);
        dateOnly.Should().BeOfType<TemporalPredicate>().Which.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(new DateOnly(2026, 6, 1));
        (instantDto, instantDto.Offset).Should().Be((new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), TimeSpan.Zero));
        (startDto, startDto.Offset).Should().Be((new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), TimeSpan.Zero));
        (endDto, endDto.Offset).Should().Be((new DateTimeOffset(2026, 6, 2, 0, 0, 0, TimeSpan.Zero), TimeSpan.Zero));
        (typedDto, typedDto.Offset).Should().Be((new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), TimeSpan.Zero));
    }

    [UnitTest]
    public void ParseFilter_MultilineEnvelopeAndTypedLiterals_ParseCleanly()
    {
        var envelope = ParseGeometry("<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\"><fes:BBOX><fes:ValueReference>geom</fes:ValueReference><gml:Envelope srsName=\"EPSG:3857\"><gml:lowerCorner>\n  -10.5\n  20.25</gml:lowerCorner><gml:upperCorner>\n  10.5\n  40.75</gml:upperCorner></gml:Envelope></fes:BBOX></fes:Filter>");
        envelope.EnvelopeInternal.MinX.Should().Be(-10.5);
        envelope.EnvelopeInternal.MaxY.Should().Be(40.75);
        ParseTypedLiteral("xs:boolean", "1").Should().Be(new Literal(true, LiteralType.Boolean));
        ParseTypedLiteral("xs:boolean", "0").Should().Be(new Literal(false, LiteralType.Boolean));
        ParseTypedLiteral("xs:integer", "3000000000").Should().Be(new Literal(3_000_000_000L, LiteralType.Number));
        ParseTypedLiteral("xs:integer", "99999999999999999999").Should().Be(new Literal(99999999999999999999m, LiteralType.Number));
    }

    [UnitTheory]
    [InlineData("xs:boolean", "yes")]
    [InlineData("xs:integer", "not_a_number")]
    [InlineData("xs:int", "3000000000")]
    public void ParseFilter_InvalidTypedLiterals_ThrowReportableParseException(string typeHint, string rawValue)
    {
        var act = () => ParseTypedLiteral(typeHint, rawValue);
        act.Should().Throw<Fes20ParseException>()
            .Which.ClientReason.Should().NotBeNullOrWhiteSpace()
            .And.Contain(typeHint)
            .And.NotContain(rawValue);
    }

    private static Literal ParseTypedLiteral(string typeHint, string rawValue)
        => Fes20Parser.ParseFilter($"""<fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0"><fes:PropertyIsEqualTo><fes:ValueReference>v</fes:ValueReference><fes:Literal type="{typeHint}">{rawValue}</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>""")
            .Should().BeOfType<BinaryExpression>().Which.Right.Should().BeOfType<Literal>().Subject;

    private static Geometry ParseGeometry(string filterXml)
    {
        var spatial = Fes20Parser.ParseFilter(filterXml).Should().BeOfType<SpatialPredicate>().Subject;
        var literal = spatial.Right.Should().BeOfType<GeometryLiteral>().Subject;
        return new WKBReader().Read(literal.Wkb);
    }
}

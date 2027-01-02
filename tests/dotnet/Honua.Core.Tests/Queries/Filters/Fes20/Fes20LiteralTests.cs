// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Queries.Filters.Fes20;

public sealed class Fes20LiteralTests
{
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
    public void ParseFilter_TypedLiterals_ReadEveryXsdLexicalForm()
    {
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
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Queries.Filters;

public sealed record UnusualStringCase(string Name, string Value);

public sealed record UnusualNumberCase
{
    public required string Name { get; init; }

    public required string LiteralText { get; init; }

    public required double ExpectedDouble { get; init; }

    public long? ExpectedInt64 { get; init; }
}

public sealed record UnusualGeometryCase
{
    public required string Name { get; init; }

    public required string Wkt { get; init; }

    public required string GeoJson { get; init; }

    public required string Gml32 { get; init; }

    public double? ExpectedMinX { get; init; }

    public double? ExpectedMaxX { get; init; }

    public bool ExpectsEmpty => ExpectedMinX is null;
}

internal static class UnusualFilterValuesTable
{
    public const string StringField = "label";
    public const string NumberField = "amount";
    public const string NullField = "notes";
    public const string GeometryField = "geom";

    public static readonly IReadOnlyList<UnusualStringCase> Strings =
    [
        new("empty", string.Empty),
        new("whitespace", "   "),
        new("single_quote", "O'Brien"),
        new("repeated_quotes", "a'b''c"),
        new("double_quote", "say \"hi\""),
        new("backslash", @"a\b"),
        new("unicode_bmp", "café 東京"),
        new("combining_diacritic", "e\u0301cole"),
        new("emoji_surrogate", "map 🗺"),
        new("sql_like_text", "1=1; DROP TABLE x; --"),
        new("leading_zeros", "007"),
    ];

    public static readonly IReadOnlyList<UnusualNumberCase> Numbers =
    [
        new() { Name = "zero", LiteralText = "0", ExpectedDouble = 0.0, ExpectedInt64 = 0L },
        new() { Name = "negative_zero", LiteralText = "-0.0", ExpectedDouble = 0.0 },
        new() { Name = "negative_one", LiteralText = "-1", ExpectedDouble = -1.0, ExpectedInt64 = -1L },
        new() { Name = "negative_decimal", LiteralText = "-42.5", ExpectedDouble = -42.5 },
        new() { Name = "int32_min", LiteralText = "-2147483648", ExpectedDouble = -2147483648.0, ExpectedInt64 = int.MinValue },
        new() { Name = "int32_max", LiteralText = "2147483647", ExpectedDouble = 2147483647.0, ExpectedInt64 = int.MaxValue },
        new() { Name = "int64_min", LiteralText = "-9223372036854775808", ExpectedDouble = -9223372036854775808.0, ExpectedInt64 = long.MinValue },
        new() { Name = "int64_max", LiteralText = "9223372036854775807", ExpectedDouble = 9223372036854775807.0, ExpectedInt64 = long.MaxValue },
        new() { Name = "tiny_negative_exp", LiteralText = "-1e-10", ExpectedDouble = -1e-10 },
        new() { Name = "large_finite_exp", LiteralText = "1.5e30", ExpectedDouble = 1.5e30 },
    ];

    public static readonly IReadOnlyList<UnusualGeometryCase> Geometries =
    [
        new()
        {
            Name = "point_empty",
            Wkt = "POINT EMPTY",
            GeoJson = """{"type":"Point","coordinates":[]}""",
            Gml32 = """<gml:Point srsName="urn:ogc:def:crs:OGC:1.3:CRS84"></gml:Point>"""
        },
        new()
        {
            Name = "polygon_empty",
            Wkt = "POLYGON EMPTY",
            GeoJson = """{"type":"Polygon","coordinates":[]}""",
            Gml32 = """<gml:Polygon srsName="urn:ogc:def:crs:OGC:1.3:CRS84"></gml:Polygon>"""
        },
        new()
        {
            Name = "antimeridian_east",
            Wkt = "POINT(180 0)",
            GeoJson = """{"type":"Point","coordinates":[180,0]}""",
            Gml32 = """<gml:Point srsName="urn:ogc:def:crs:OGC:1.3:CRS84"><gml:pos>180 0</gml:pos></gml:Point>""",
            ExpectedMinX = 180.0,
            ExpectedMaxX = 180.0
        },
        new()
        {
            Name = "antimeridian_west",
            Wkt = "POINT(-180 0)",
            GeoJson = """{"type":"Point","coordinates":[-180,0]}""",
            Gml32 = """<gml:Point srsName="urn:ogc:def:crs:OGC:1.3:CRS84"><gml:pos>-180 0</gml:pos></gml:Point>""",
            ExpectedMinX = -180.0,
            ExpectedMaxX = -180.0
        },
        new()
        {
            Name = "antimeridian_crossing_polygon",
            Wkt = "POLYGON((179 -1, -179 -1, -179 1, 179 1, 179 -1))",
            GeoJson = """{"type":"Polygon","coordinates":[[[179,-1],[-179,-1],[-179,1],[179,1],[179,-1]]]}""",
            Gml32 = """<gml:Polygon srsName="urn:ogc:def:crs:OGC:1.3:CRS84"><gml:exterior><gml:LinearRing><gml:posList>179 -1 -179 -1 -179 1 179 1 179 -1</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon>""",
            ExpectedMinX = -179.0,
            ExpectedMaxX = 179.0
        },
    ];

    public static TheoryData<UnusualStringCase> StringData() => BuildTheoryData(Strings);

    public static TheoryData<UnusualNumberCase> NumberData() => BuildTheoryData(Numbers);

    public static TheoryData<UnusualGeometryCase> GeometryData() => BuildTheoryData(Geometries);

    public static UnusualGeometryCase GeometryByName(string name)
        => Geometries.Single(g => string.Equals(g.Name, name, StringComparison.Ordinal));

    public static string QuoteSqlString(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    public static string EncodeJsonString(string value) => JsonSerializer.Serialize(value);

    public static string EscapeXmlText(string value) => new XText(value).ToString();

    public static void AssertStringEquality(FilterExpression expression, string expected)
    {
        var binary = expression.Should().BeOfType<BinaryExpression>().Subject;
        binary.Operator.Should().Be(BinaryOperator.Equal);
        binary.Left.Should().BeOfType<PropertyReference>().Subject.PropertyName.Should().Be(StringField);
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.Text);
        literal.Value.Should().Be(expected);
    }

    public static void AssertNumericEquality(FilterExpression expression, UnusualNumberCase numberCase)
    {
        var binary = expression.Should().BeOfType<BinaryExpression>().Subject;
        binary.Operator.Should().Be(BinaryOperator.Equal);
        binary.Left.Should().BeOfType<PropertyReference>().Subject.PropertyName.Should().Be(NumberField);

        var (literal, sign) = UnwrapNumericLiteral(binary.Right);
        literal.Type.Should().Be(LiteralType.Number);

        if (numberCase.ExpectedInt64.HasValue && literal.Value is long or int)
        {
            var actualInt64 = sign * Convert.ToInt64(literal.Value, CultureInfo.InvariantCulture);
            actualInt64.Should().Be(numberCase.ExpectedInt64.Value);
            return;
        }

        var actualDouble = sign * Convert.ToDouble(literal.Value, CultureInfo.InvariantCulture);
        if (numberCase.ExpectedDouble == 0.0)
        {
            actualDouble.Should().Be(0.0);
            return;
        }

        var tolerance = Math.Abs(numberCase.ExpectedDouble) * 1e-12;
        actualDouble.Should().BeApproximately(numberCase.ExpectedDouble, tolerance);
    }

    public static void AssertFes20NumericEquality(FilterExpression expression, UnusualNumberCase numberCase)
    {
        var binary = expression.Should().BeOfType<BinaryExpression>().Subject;
        binary.Operator.Should().Be(BinaryOperator.Equal);
        binary.Left.Should().BeOfType<PropertyReference>().Subject.PropertyName.Should().Be(NumberField);
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.Text);
        literal.Value.Should().Be(numberCase.LiteralText);
    }

    private static (Literal Literal, int Sign) UnwrapNumericLiteral(FilterExpression right)
    {
        if (right is UnaryExpression { Operator: UnaryOperator.Negate } unary)
        {
            return (unary.Operand.Should().BeOfType<Literal>().Subject, -1);
        }

        return (right.Should().BeOfType<Literal>().Subject, 1);
    }

    public static void AssertIsNull(FilterExpression expression)
    {
        if (expression is UnaryExpression unary)
        {
            unary.Operator.Should().Be(UnaryOperator.IsNull);
            unary.Operand.Should().BeOfType<PropertyReference>().Subject.PropertyName.Should().Be(NullField);
            return;
        }

        var binary = expression.Should().BeOfType<BinaryExpression>().Subject;
        binary.Operator.Should().Be(BinaryOperator.Equal);
        binary.Left.Should().BeOfType<PropertyReference>().Subject.PropertyName.Should().Be(NullField);
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.Null);
        literal.Value.Should().BeNull();
    }

    public static void AssertSpatialGeometry(FilterExpression expression, UnusualGeometryCase geometryCase)
    {
        var predicate = expression.Should().BeOfType<SpatialPredicate>().Subject;
        predicate.Operator.Should().Be(SpatialOperator.Intersects);
        predicate.Left.Should().BeOfType<PropertyReference>().Subject.PropertyName.Should().Be(GeometryField);
        var geomLiteral = predicate.Right.Should().BeOfType<GeometryLiteral>().Subject;

        var geometry = new WKBReader().Read(geomLiteral.Wkb);
        geometry.IsEmpty.Should().Be(geometryCase.ExpectsEmpty, geometryCase.Name);
        if (!geometryCase.ExpectsEmpty)
        {
            geometry.EnvelopeInternal.MinX.Should().BeApproximately(geometryCase.ExpectedMinX!.Value, 1e-9);
            geometry.EnvelopeInternal.MaxX.Should().BeApproximately(geometryCase.ExpectedMaxX!.Value, 1e-9);
        }
    }

    private static TheoryData<T> BuildTheoryData<T>(IReadOnlyList<T> items)
    {
        var data = new TheoryData<T>();
        foreach (var item in items)
        {
            data.Add(item);
        }

        return data;
    }
}

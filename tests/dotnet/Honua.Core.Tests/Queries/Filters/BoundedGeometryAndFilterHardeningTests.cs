// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Geometries;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.TestKit.Attributes;
using Moq;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Queries.Filters;

public sealed class BoundedGeometryAndFilterHardeningTests
{
    private readonly FilterExpressionService _service = new(Mock.Of<IFilterExpressionTranslator>());

    [UnitTest]
    public void EnsureWktNestingDepth_200LevelGeometryCollection_ThrowsArgumentException()
    {
        var nestedWkt = BuildNestedGeometryCollectionWkt(200);

        var act = () => BoundedGeometryNestingGuard.EnsureWktNestingDepth(nestedWkt, "WKT literal");

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum nesting depth of {BoundedGeometryNestingGuard.MaxWktNestingDepth}*");
    }

    [UnitTest]
    public void Parse_Cql2With200LevelNestedGeometryCollectionWkt_ReturnsFailureWithoutStackOverflow()
    {
        var nestedWkt = BuildNestedGeometryCollectionWkt(200);

        var result = _service.Parse(FilterLanguage.Cql2Text, $"S_INTERSECTS(geom, {nestedWkt})");

        result.IsSuccess.Should().BeFalse();
        result.Expression.Should().BeNull();
    }

    [UnitTest]
    public void Parse_ODataWith200LevelNestedGeometryCollectionWkt_ReturnsFailureWithoutStackOverflow()
    {
        var nestedWkt = BuildNestedGeometryCollectionWkt(200);

        var result = _service.Parse(FilterLanguage.OData, $"geo.intersects(geom, geography'{nestedWkt}')");

        result.IsSuccess.Should().BeFalse();
        result.Expression.Should().BeNull();
    }

    [UnitTest]
    public void EnsureWkbNestingDepth_200LevelGeometryCollection_ThrowsArgumentException()
    {
        var nestedWkb = BuildNestedGeometryCollectionWkb(200);

        var act = () => BoundedGeometryNestingGuard.EnsureWkbNestingDepth(nestedWkb, "WKB geometry");

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum nesting depth of {BoundedGeometryNestingGuard.MaxWkbNestingDepth}*");
    }

    [UnitTest]
    public void Parse_Cql2WithDeeplyNestedArrayLiterals_ReturnsFailure()
    {
        var depth = FilterParserGuard.MaxExpressionDepth + 20;
        var deepArray = string.Concat(Enumerable.Repeat("(", depth)) +
                        "1, 2" +
                        string.Concat(Enumerable.Repeat(")", depth));
        var filter = $"A_EQUALS(tags, {deepArray})";

        var result = _service.Parse(FilterLanguage.Cql2Text, filter);

        result.IsSuccess.Should().BeFalse();
        result.Expression.Should().BeNull();
    }

    [UnitTest]
    public void Parse_Cql2WithDeeplyNestedCaseiPattern_ReturnsFailure()
    {
        var depth = FilterParserGuard.MaxExpressionDepth + 10;
        var pattern = string.Concat(Enumerable.Repeat("CASEI(", depth)) +
                      "'abc'" +
                      string.Concat(Enumerable.Repeat(")", depth));

        var result = _service.Parse(FilterLanguage.Cql2Text, $"name LIKE {pattern}");

        result.IsSuccess.Should().BeFalse();
        result.Expression.Should().BeNull();
    }

    [UnitTest]
    public void Fes20ParseFilter_XmlExceedingMaxElementDepth_ThrowsFes20ParseException()
    {
        var depth = RemoteXmlDocumentParser.DefaultMaxElementDepth + 20;
        var xml = "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\">" +
                  string.Concat(Enumerable.Repeat("<gml:a>", depth)) +
                  "x" +
                  string.Concat(Enumerable.Repeat("</gml:a>", depth)) +
                  "</fes:Filter>";

        var act = () => Fes20Parser.ParseFilter(xml);

        act.Should().Throw<Fes20ParseException>();
    }

    [UnitTest]
    public void Parse_ODataNestedReplaceAmplificationChain_ReturnsFailure()
    {
        var filter = "replace(replace(replace(replace(replace('aaaaaaaaaa', 'a', 'aaaaaaaaaa'), 'a', 'aaaaaaaaaa'), 'a', 'aaaaaaaaaa'), 'a', 'aaaaaaaaaa'), 'a', 'aaaaaaaaaa') eq 'x'";

        var result = _service.Parse(FilterLanguage.OData, filter);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("derived string exceeds the maximum length");
    }

    [UnitTest]
    public void Parse_GeoServicesSqlNestedReplaceOnPropertyAmplificationChain_ReturnsFailure()
    {
        var filter = "REPLACE(REPLACE(REPLACE(name, 'a', 'aaaaaaaaaa'), 'a', 'aaaaaaaaaa'), 'a', 'aaaaaaaaaa') = 'x'";

        var result = _service.Parse(FilterLanguage.GeoServicesSql, filter);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("derived string exceeds the maximum length");
    }

    [UnitTest]
    public void Parse_ODataNestedConcatAmplificationChain_ReturnsFailure()
    {
        var chunk = new string('a', 1_024);
        var inner = $"concat('{chunk}', '{chunk}', '{chunk}', '{chunk}', '{chunk}', '{chunk}', '{chunk}', '{chunk}')";
        var filter = $"concat({inner}, {inner}, {inner}, {inner}, {inner}, {inner}, {inner}, {inner}, {inner}) eq 'x'";

        var result = _service.Parse(FilterLanguage.OData, filter);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("derived string exceeds the maximum length");
    }

    [UnitTest]
    public void Parse_ExcessiveReplaceNestingDepth_ReturnsFailure()
    {
        var expr = "'abc'";
        for (var i = 0; i < FilterStringAmplificationGuard.MaxStringReplacementDepth + 1; i++)
        {
            expr = $"replace({expr}, 'a', 'b')";
        }

        var result = _service.Parse(FilterLanguage.OData, $"{expr} eq 'x'");

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("maximum string replacement nesting depth");
    }

    [UnitTest]
    public void Parse_LegitimateReplaceAndConcat_Succeeds()
    {
        var odata = _service.Parse(FilterLanguage.OData, "concat(replace(Name, 'St', 'Street'), ' City') eq 'Main Street City'");
        var sql = _service.Parse(FilterLanguage.GeoServicesSql, "CONCAT(REPLACE(name, 'St', 'Street'), ' City') = 'Main Street City'");

        odata.IsSuccess.Should().BeTrue(odata.ErrorMessage);
        sql.IsSuccess.Should().BeTrue(sql.ErrorMessage);
    }

    [UnitTest]
    public void Parse_FilterTextExceedingMaxFilterLength_ReturnsFailure()
    {
        var oversized = new string(' ', FilterParserGuard.MaxFilterTextLength + 1) + "a = 1";

        var result = _service.Parse(FilterLanguage.GeoServicesSql, oversized);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("exceeds the maximum length");
    }

    [UnitTheory]
    [InlineData("COALESCE({0}, '')")]
    [InlineData("NULLIF({0}, '')")]
    [InlineData("IIF(1 = 1, {0}, '')")]
    [InlineData("CASE WHEN 1 = 1 THEN {0} ELSE '' END")]
    [InlineData("CAST({0} AS VARCHAR)")]
    public void Parse_GeoServicesSqlWrappedReplaceAmplificationChain_ReturnsFailure(string wrapperTemplate)
    {
        var seed = $"'{new string('a', 1_000)}'";
        var r1 = $"REPLACE({string.Format(System.Globalization.CultureInfo.InvariantCulture, wrapperTemplate, seed)}, 'a', '{new string('b', 256)}')";
        var r2 = $"REPLACE({string.Format(System.Globalization.CultureInfo.InvariantCulture, wrapperTemplate, r1)}, 'b', '{new string('c', 256)}')";
        var filter = $"LENGTH({r2}) > 0";

        var result = _service.Parse(FilterLanguage.GeoServicesSql, filter);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("derived string exceeds the maximum length");
    }

    [UnitTest]
    public void Parse_GeoServicesSqlColumnSingleStepHighFactorReplace_ReturnsFailure()
    {
        var replacement = new string('b', 255);
        var filter = $"REPLACE(name, 'a', '{replacement}') = 'x'";

        var result = _service.Parse(FilterLanguage.GeoServicesSql, filter);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("derived string exceeds the maximum length");
    }

    [UnitTest]
    public void Parse_GeoServicesSqlLegitimateCoalesceReplace_Succeeds()
    {
        var result = _service.Parse(
            FilterLanguage.GeoServicesSql,
            "COALESCE(REPLACE(name, 'St', 'Street'), '') = 'Main Street'");

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTest]
    public void EnsureWkbNestingDepth_InvalidByteOrderWithDeepNesting_FailsClosed()
    {
        var wkb = BuildNestedGeometryCollectionWkb(200);
        wkb[0] = 2;

        var act = () => BoundedGeometryNestingGuard.EnsureWkbNestingDepth(wkb, "WKB geometry");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*invalid WKB byte order*");
    }

    [UnitTheory]
    [InlineData(0x00010007u)]
    [InlineData(4007u)]
    [InlineData(99u)]
    public void EnsureWkbNestingDepth_InvalidGeometryTypeWord_FailsClosed(uint invalidTypeWord)
    {
        var wkb = BuildNestedGeometryCollectionWkb(200);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1, 4), invalidTypeWord);

        var act = () => BoundedGeometryNestingGuard.EnsureWkbNestingDepth(wkb, "WKB geometry");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*unsupported WKB geometry type*");
    }

    [UnitTheory]
    [InlineData(1002u | 0x40000000u)]
    [InlineData(1003u | 0xC0000000u)]
    [InlineData(2001u | 0x80000000u)]
    [InlineData(2003u | 0xC0000000u)]
    [InlineData(3003u | 0x80000000u)]
    [InlineData(3003u | 0x40000000u)]
    public void EnsureWkbNestingDepth_ConflictingIsoAndEwkbDimensionFlags_FailsClosed(uint mixedTypeWord)
    {
        var wkb = BuildNestedGeometryCollectionWkb(1);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1, 4), mixedTypeWord);

        var act = () => BoundedGeometryNestingGuard.EnsureWkbNestingDepth(wkb, "WKB geometry");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*unsupported WKB geometry type*");
    }

    [UnitTheory]
    [InlineData(Ordinates.XYZ)]
    [InlineData(Ordinates.XYM)]
    [InlineData(Ordinates.XYZM)]
    public void EnsureWkbNestingDepth_ConsistentDualIsoAndEwkbDimensionFlags_Succeeds(Ordinates ordinates)
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var polygon = factory.CreatePolygon([
            new CoordinateZM(0, 0, 1, 10),
            new CoordinateZM(0, 1, 2, 20),
            new CoordinateZM(1, 1, 3, 30),
            new CoordinateZM(0, 0, 1, 10)
        ]);
        var multiPolygon = factory.CreateMultiPolygon([polygon]);
        var wkb = new GeometryWkbWriter
        {
            EmbedsSrid = true,
            WritesZ = ordinates.HasFlag(Ordinates.Z),
            WritesM = ordinates.HasFlag(Ordinates.M)
        }.Write(multiPolygon);

        var rawType = BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4));
        ((rawType & ~0xE0000000u) / 1000).Should().BeGreaterThan(0);
        (rawType & 0xC0000000u).Should().NotBe(0u);

        var act = () => BoundedGeometryNestingGuard.EnsureWkbNestingDepth(wkb, "WKB geometry");

        act.Should().NotThrow();
    }

    [UnitTest]
    public void EnsureWkbNestingDepth_MalformedSiblingBeforeDeepNesting_FailsClosed()
    {
        var deepChild = BuildNestedGeometryCollectionWkb(200);
        using var stream = new MemoryStream();
        Span<byte> root = stackalloc byte[9];
        root[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(root[1..5], 7u);
        BinaryPrimitives.WriteUInt32LittleEndian(root[5..9], 2u);
        stream.Write(root);

        Span<byte> badSibling = stackalloc byte[5];
        badSibling[0] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(badSibling[1..5], 1u);
        stream.Write(badSibling);
        stream.Write(deepChild);

        var act = () => BoundedGeometryNestingGuard.EnsureWkbNestingDepth(stream.ToArray(), "WKB geometry");

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void EnsureWkbNestingDepth_ConcatenatedValidGeometries_Succeeds()
    {
        var first = BuildNestedGeometryCollectionWkb(1);
        var concatenated = new byte[first.Length * 2];
        first.CopyTo(concatenated, 0);
        first.CopyTo(concatenated, first.Length);

        var act = () => BoundedGeometryNestingGuard.EnsureWkbNestingDepth(concatenated, "WKB geometry");

        act.Should().NotThrow();
    }

    [UnitTest]
    public void EnsureWktNestingDepth_LeadingClosingParenBeforeDeepNesting_FailsClosed()
    {
        var wkt = ")" + BuildNestedGeometryCollectionWkt(200);

        var act = () => BoundedGeometryNestingGuard.EnsureWktNestingDepth(wkt, "WKT literal");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*unbalanced parentheses*");
    }

    [UnitTest]
    public void WktCrsScope_FindMember_SkipsQuotedKeywordsAndMatchesTopLevelMember()
    {
        var quotedNoise = string.Concat(Enumerable.Repeat("PROJCS[", 20_000));
        var wkt = $"COMPD_CS[\"{quotedNoise}\",PROJCS[\"Real\",GEOGCS[\"WGS84\"]]]";

        var member = Honua.Core.Features.FileImport.Services.WktCrsScope.FindMember(wkt, "PROJCS");

        member.Should().NotBeNull();
        wkt[member!.Value.Start..(member.Value.End + 1)].Should().Be("PROJCS[\"Real\",GEOGCS[\"WGS84\"]]");
    }

    private static string BuildNestedGeometryCollectionWkt(int depth)
        => string.Concat(Enumerable.Repeat("GEOMETRYCOLLECTION(", depth)) +
           "POINT(0 0)" +
           new string(')', depth);

    private static byte[] BuildNestedGeometryCollectionWkb(int depth)
    {
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[9];
        for (var i = 0; i < depth; i++)
        {
            header[0] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(header[1..5], 7u);
            BinaryPrimitives.WriteUInt32LittleEndian(header[5..9], 1u);
            stream.Write(header);
        }

        Span<byte> point = stackalloc byte[21];
        point[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(point[1..5], 1u);
        BinaryPrimitives.WriteDoubleLittleEndian(point[5..13], 0.0);
        BinaryPrimitives.WriteDoubleLittleEndian(point[13..21], 0.0);
        stream.Write(point);
        return stream.ToArray();
    }

    [UnitTheory]
    [InlineData("objectid")]
    [InlineData("object_id")]
    public void FilterFieldSchema_ObjectIdAlias_ResolvesAsBigInteger(string fieldName)
    {
        var schema = FilterFieldSchema.From(new MetadataV2Object());

        schema.TryGetFieldType(fieldName, out var fieldType).Should().BeTrue();
        fieldType.Should().Be(MetadataV2FieldType.BigInteger);
    }

    [UnitTheory]
    [InlineData("created")]
    [InlineData("updated")]
    [InlineData("created_at")]
    [InlineData("updated_at")]
    [InlineData("shape")]
    [InlineData("layer_id")]
    public void FilterFieldSchema_DeclaredFieldMatchingBuiltInName_UsesDeclaredType(string fieldName)
    {
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = fieldName, Type = MetadataV2FieldType.String }]
        };
        var schema = FilterFieldSchema.From(resource);

        schema.TryGetFieldType(fieldName, out var fieldType).Should().BeTrue();
        fieldType.Should().Be(MetadataV2FieldType.String);
    }

    [UnitTheory]
    [InlineData("created", MetadataV2FieldType.DateTime)]
    [InlineData("updated", MetadataV2FieldType.DateTime)]
    [InlineData("created_at", MetadataV2FieldType.DateTime)]
    [InlineData("updated_at", MetadataV2FieldType.DateTime)]
    [InlineData("shape", MetadataV2FieldType.Geometry)]
    [InlineData("layer_id", MetadataV2FieldType.Integer)]
    public void FilterFieldSchema_UndeclaredBuiltInName_UsesBuiltInType(string fieldName, MetadataV2FieldType expected)
    {
        var schema = FilterFieldSchema.From(new MetadataV2Object());

        schema.TryGetFieldType(fieldName, out var fieldType).Should().BeTrue();
        fieldType.Should().Be(expected);
    }
}

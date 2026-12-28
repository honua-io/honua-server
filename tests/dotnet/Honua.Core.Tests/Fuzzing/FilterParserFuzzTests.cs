// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Core.Queries.Filters.OData;

namespace Honua.Core.Tests.Fuzzing;

public sealed class FilterParserFuzzTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Cql2Parser_SeededFuzz_NeverThrowsUnexpectedOrLeaksNonFinite()
    {
        var rng = new Random(1001);
        var parser = new Cql2Parser();
        string[] corpus =
        [
            "a = 1 AND b = 'hello'",
            "name NOT LIKE CASEI(ACCENTI('café%'))",
            "x BETWEEN -9223372036854775808 AND 9223372036854775807",
            "S_DWITHIN(geom, BBOX(-180, -90, 180, 90), 500)",
            "T_DURING(ts, INTERVAL('2020-01-01', '2021-01-01'))",
            "A_CONTAINS(tags, ('a', 'b'))",
            "\"My\"\"Field\" = 'it''s'",
        ];
        string[] tokens =
        [
            "a", "geom", "1", "-1", "1e999", "9223372036854775808", "'x'", "\"f\"",
            "(", ")", ",", "+", "-", "*", "/", "%", "^", "=", "<>", "AND", "OR", "NOT",
            "LIKE", "BETWEEN", "IN", "IS", "NULL", "TRUE", "FALSE", "POINT", "BBOX",
            "S_INTERSECTS", "T_DURING", "A_CONTAINS", "CASEI", "DATE", "NaN", "Infinity",
        ];

        for (var i = 0; i < ParserFuzzHelpers.FastFuzzIterationsPerParser; i++)
        {
            var input = i % 2 == 0
                ? ParserFuzzHelpers.MutateString(rng, corpus[rng.Next(corpus.Length)])
                : ParserFuzzHelpers.GenerateTokenSoup(rng, tokens, 18);
            ParseAndAssertCql2(parser, input);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Fes20Parser_SeededFuzz_NeverThrowsUnexpectedOrLeaksNonFinite()
    {
        var rng = new Random(3003);
        const string fes = ParserFuzzHelpers.FesNamespaces;
        string[] corpus =
        [
            $"<fes:Filter {fes}><fes:PropertyIsEqualTo><fes:ValueReference>a</fes:ValueReference><fes:Literal>1</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>",
            $"<fes:Filter {fes}><fes:BBOX><gml:Envelope srsName=\"CRS:84\"><gml:lowerCorner>10 20</gml:lowerCorner><gml:upperCorner>15 25</gml:upperCorner></gml:Envelope></fes:BBOX></fes:Filter>",
            $"<fes:Filter {fes}><fes:Intersects><fes:ValueReference>g</fes:ValueReference><gml:Point srsDimension=\"3\"><gml:pos>1 2 3</gml:pos></gml:Point></fes:Intersects></fes:Filter>",
            $"<fes:Filter {fes}><fes:DWithin><fes:ValueReference>g</fes:ValueReference><gml:Point><gml:pos>0 0</gml:pos></gml:Point><fes:Distance uom=\"km\">5</fes:Distance></fes:DWithin></fes:Filter>",
        ];

        for (var i = 0; i < ParserFuzzHelpers.FastFuzzIterationsPerParser; i++)
        {
            var input = ParserFuzzHelpers.MutateString(rng, corpus[rng.Next(corpus.Length)]);
            try
            {
                ParserFuzzHelpers.AssertExpressionInvariants(Fes20Parser.ParseFilter(input));
            }
            catch (Fes20ParseException ex)
            {
                ParserFuzzHelpers.AssertNoMaskedBug(ex);
            }
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ODataFilterParser_SeededFuzz_AlwaysThrowsODataFilterParseExceptionAndFiniteAst()
    {
        var rng = new Random(4004);
        var parser = new ODataFilterParser();
        string[] corpus =
        [
            "a eq 1 and b ne 'closed'",
            "not (a eq 1 or a eq 2)",
            "substring(name, 1, 3) eq 'abc'",
            "concat(a, b) eq 'ab'",
            "geo.intersects(geom, geography'POINT(10 20)')",
            "st_relate(geom, geography'POINT(0 0)', 'T*F**F***')",
        ];
        string[] tokens =
        [
            "a", "b", "eq", "ne", "gt", "in", "and", "or", "not", "add", "div", "mod",
            "true", "null", "0", "1", "1e999", "'x'", "(", ")", ",", "substring", "concat",
            "now", "contains", "geo.intersects", "geography'POINT(0 0)'", "2020-01-01",
        ];

        for (var i = 0; i < ParserFuzzHelpers.FastFuzzIterationsPerParser; i++)
        {
            var input = i % 2 == 0
                ? ParserFuzzHelpers.MutateString(rng, corpus[rng.Next(corpus.Length)])
                : ParserFuzzHelpers.GenerateTokenSoup(rng, tokens, 18);
            ParseAndAssertOData(parser, input);
        }
    }

    private static void ParseAndAssertCql2(Cql2Parser parser, string input)
    {
        try
        {
            ParserFuzzHelpers.AssertExpressionInvariants(parser.Parse(input));
        }
        catch (ArgumentException ex)
        {
            ParserFuzzHelpers.AssertNoMaskedBug(ex);
        }
    }

    private static void ParseAndAssertOData(ODataFilterParser parser, string input)
    {
        try
        {
            ParserFuzzHelpers.AssertExpressionInvariants(parser.Parse(input));
        }
        catch (ODataFilterParseException ex)
        {
            ParserFuzzHelpers.AssertNoMaskedBug(ex);
        }
        catch (ArgumentException ex) when (string.IsNullOrWhiteSpace(input) && ex.ParamName == "filter")
        {
            // Empty/whitespace input is documented to throw ArgumentException.
        }
    }
}

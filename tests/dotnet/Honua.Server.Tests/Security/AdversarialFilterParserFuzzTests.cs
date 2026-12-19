// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Core.Queries.Filters.OData;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.PropertyBased;
using static Honua.Server.Tests.Security.AdversarialProbeRunner;

namespace Honua.Server.Tests.Security;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class AdversarialFilterParserFuzzTests
{
    [UnitTest]
    public void Cql2TextParser_AdversarialCorpus_RejectsWithExpectedExceptionWithinBudget()
    {
        var findings = new List<string>();
        var parser = new Cql2Parser();
        foreach (var input in BuildCql2TextCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "Cql2Text",
                Input = input,
                Act = () => _ = parser.Parse(input),
                IsExpected = static ex => ex is ArgumentException
            }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    [UnitTest]
    public void Cql2JsonParser_AdversarialCorpus_RejectsWithExpectedExceptionWithinBudget()
    {
        var findings = new List<string>();
        var parser = new Cql2JsonParser();
        foreach (var input in BuildCql2JsonCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "Cql2Json",
                Input = input,
                Act = () => _ = parser.Parse(input),
                IsExpected = static ex => ex is ArgumentException
            }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    [UnitTest]
    public void Fes20Parser_AdversarialCorpus_RejectsWithExpectedExceptionWithinBudget()
    {
        var findings = new List<string>();
        foreach (var input in BuildFesCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "Fes20",
                Input = input,
                Act = () => _ = Fes20Parser.ParseFilter(input),
                IsExpected = static ex => ex is Fes20ParseException
            }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    [UnitTest]
    public void GeoServicesSqlParser_AdversarialCorpus_RejectsWithExpectedExceptionWithinBudget()
    {
        var findings = new List<string>();
        var parser = new GeoServicesSqlParser();
        foreach (var input in BuildGeoServicesSqlCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "GeoServicesSql",
                Input = input,
                Act = () => _ = parser.Parse(input),
                IsExpected = static ex => ex is ArgumentException
            }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    [UnitTest]
    public void NonFiniteNumbers_FilterParsers_NeverAcceptInfinityOrNaN()
    {
        var findings = new List<string>();
        var cql2Json = new Cql2JsonParser();
        var odata = new ODataFilterParser();
        var sql = new GeoServicesSqlParser();
        foreach (var token in AdversarialInputGenerators.NonFiniteNumberTokens())
        {
            var json = $"{{\"op\":\"=\",\"args\":[{{\"property\":\"a\"}},{token}]}}";
            var fes = $"<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><PropertyIsEqualTo><ValueReference>a</ValueReference><Literal type=\"xs:double\">{token}</Literal></PropertyIsEqualTo></Filter>";
            CheckRejectsNonFinite(new NonFiniteCase { Label = "Cql2Json", Input = json, Parse = () => cql2Json.Parse(json) }, findings);
            CheckRejectsNonFinite(new NonFiniteCase { Label = "Fes20Double", Input = fes, Parse = () => Fes20Parser.ParseFilter(fes) }, findings);
            CheckRejectsNonFinite(new NonFiniteCase { Label = "ODataFilter", Input = $"a eq {token}", Parse = () => odata.Parse($"a eq {token}") }, findings);
            CheckRejectsNonFinite(new NonFiniteCase { Label = "GeoServicesSql", Input = $"a = {token}", Parse = () => sql.Parse($"a = {token}") }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    private static List<string> BuildCql2TextCorpus()
    {
        string[] seeds =
        [
            "a = 1",
            "name = 'hello' AND age >= 10",
            "S_INTERSECTS(geom, POLYGON((0 0, 1 0, 1 1, 0 1, 0 0)))",
            "S_DWITHIN(geom, POINT(0 0), 10)",
            "a IN (1, 2, 3)",
            "CASEI(name) LIKE CASEI('foo%')"
        ];
        var list = AdversarialInputGenerators.MutatedCorpus(seeds, FuzzIterations).ToList();
        list.AddRange(AdversarialInputGenerators.UnicodeAndControlPayloads().Select(static u => $"name = '{u}'"));
        list.AddRange(AdversarialInputGenerators.NonFiniteNumberTokens().Select(static n => $"a = {n}"));
        list.Add(AdversarialInputGenerators.BuildNestedParens(200, "a = 1"));
        list.Add(AdversarialInputGenerators.BuildChainedInfix("1", "+", 5_000));
        list.Add(AdversarialInputGenerators.BuildChainedInfix("a = 1", "AND", 500));
        list.Add("a IN (" + string.Join(",", Enumerable.Range(0, 2_100)) + ")");
        list.Add("\"" + new string('a', 100_000) + "\" = 1");
        list.Add("'" + new string('a', 100_000) + "' = a");
        list.Add(AdversarialInputGenerators.BuildNestedWktCollection(80).Insert(0, "S_INTERSECTS(geom, ") + ")");
        list.Add("a = 1 ^ " + string.Join(" ^ ", Enumerable.Repeat("2", 120)));
        return list;
    }

    private static List<string> BuildCql2JsonCorpus()
    {
        string[] seeds =
        [
            """{"op":"=","args":[{"property":"a"},1]}""",
            """{"op":"and","args":[{"op":"=","args":[{"property":"a"},1]},{"op":"isNull","args":[{"property":"b"}]}]}""",
            """{"op":"s_intersects","args":[{"property":"geom"},{"type":"Point","coordinates":[0,0]}]}""",
            """{"op":"in","args":[{"property":"a"},[1,2,3]]}""",
            """{"op":"between","args":[{"property":"a"},1,10]}"""
        ];
        var list = AdversarialInputGenerators.MutatedCorpus(seeds, FuzzIterations).ToList();
        list.Add(AdversarialInputGenerators.BuildNestedCql2JsonNot(80));
        list.Add(AdversarialInputGenerators.BuildNestedCql2JsonNot(40));
        list.AddRange(AdversarialInputGenerators.NonFiniteNumberTokens().Select(static n => $"{{\"op\":\"=\",\"args\":[{{\"property\":\"a\"}},{n}]}}"));
        list.Add("""{"op":"=","args":[{"property":"a"},""" + "\"" + new string('x', 70_000) + "\"]}");
        list.Add("""{"op":"s_intersects","args":[{"property":"geom"},{"bbox":[0,0,1,1]}]}""");
        list.Add("""{"op":"s_intersects","args":[{"property":"geom"},{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1]]]}]}""");
        return list;
    }

    private static List<string> BuildFesCorpus()
    {
        var list = AdversarialInputGenerators.MaliciousXmlPayloads().ToList();
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><Intersects><ValueReference>g</ValueReference><gml:Polygon xmlns:gml=\"http://www.opengis.net/gml/3.2\"><gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></Intersects></Filter>");
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><Intersects><ValueReference>g</ValueReference><gml:Polygon xmlns:gml=\"http://www.opengis.net/gml/3.2\"><gml:exterior><gml:LinearRing><gml:posList>0 0 1 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></Intersects></Filter>");
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><Intersects><ValueReference>g</ValueReference><gml:LineString xmlns:gml=\"http://www.opengis.net/gml/3.2\"><gml:posList>0 0</gml:posList></gml:LineString></Intersects></Filter>");
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><Intersects><ValueReference>g</ValueReference><gml:Polygon xmlns:gml=\"http://www.opengis.net/gml/3.2\"><gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 2 2</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></Intersects></Filter>");
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><PropertyIsLike wildCard=\"\" singleChar=\"_\" escapeChar=\"\\\"><ValueReference>a</ValueReference><Literal>x</Literal></PropertyIsLike></Filter>");
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><PropertyIsEqualTo><ValueReference>a</ValueReference><Literal type=\"xs:double\">NaN</Literal></PropertyIsEqualTo></Filter>");
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><PropertyIsEqualTo><ValueReference>a</ValueReference><Literal type=\"xs:double\">Infinity</Literal></PropertyIsEqualTo></Filter>");
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><BBOX><ValueReference>g</ValueReference><gml:Envelope xmlns:gml=\"http://www.opengis.net/gml/3.2\"><gml:lowerCorner>NaN 0</gml:lowerCorner><gml:upperCorner>1 1</gml:upperCorner></gml:Envelope></BBOX></Filter>");
        list.Add("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><DWithin><ValueReference>g</ValueReference><gml:Point xmlns:gml=\"http://www.opengis.net/gml/3.2\"><gml:pos>0 0</gml:pos></gml:Point><Distance uom=\"km\">1e308</Distance></DWithin></Filter>");
        list.AddRange(AdversarialInputGenerators.MutatedCorpus(
        [
            "<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><PropertyIsEqualTo><ValueReference>a</ValueReference><Literal>1</Literal></PropertyIsEqualTo></Filter>"
        ], 100));
        return list;
    }

    private static List<string> BuildGeoServicesSqlCorpus()
    {
        string[] seeds =
        [
            "OBJECTID = 1",
            "name LIKE 'abc%' ESCAPE '\\'",
            "CASE WHEN a > 1 THEN 1 ELSE 0 END = 1",
            "a || b = 'xy'",
            "CAST(a AS VARCHAR) = '1'",
            "EXTRACT(YEAR FROM d) = 2024"
        ];
        var list = AdversarialInputGenerators.MutatedCorpus(seeds, FuzzIterations).ToList();
        list.AddRange(AdversarialInputGenerators.UnicodeAndControlPayloads().Select(static u => $"name = '{u}'"));
        list.Add(AdversarialInputGenerators.BuildNestedParens(200, "a = 1"));
        list.Add(AdversarialInputGenerators.BuildChainedInfix("a", "||", 2_500));
        list.Add(AdversarialInputGenerators.BuildChainedInfix("1", "+", 5_000));
        list.Add("\"" + new string('a', 100_000) + "\" = 1");
        list.Add("[" + new string('a', 100_000) + "] = 1");
        list.Add("#" + new string('1', 100_000) + "# = d");
        return list;
    }
}

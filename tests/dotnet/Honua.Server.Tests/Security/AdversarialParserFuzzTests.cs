// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Geometries;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Core.Queries.Filters.OData;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.Soap;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.PropertyBased;
using Microsoft.AspNetCore.Http;
using NetTopologySuite.IO;
using SkiaSharp;

namespace Honua.Server.Tests.Security;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class AdversarialParserFuzzTests
{
    private const int FuzzIterations = 250;
    private static readonly TimeSpan MaxSingleCallDuration = TimeSpan.FromMilliseconds(500);

    private readonly record struct ProbeCase
    {
        public required string Label { get; init; }
        public required string Input { get; init; }
        public required Action Act { get; init; }
        public required Func<Exception, bool> IsExpected { get; init; }
    }

    private readonly record struct AsyncProbeCase
    {
        public required string Label { get; init; }
        public required string Input { get; init; }
        public required Func<Task> Act { get; init; }
        public required Func<Exception, bool> IsExpected { get; init; }
    }

    private readonly record struct NonFiniteCase
    {
        public required string Label { get; init; }
        public required string Input { get; init; }
        public required Func<FilterExpression> Parse { get; init; }
    }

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
    public void GeoServicesGeometryAndCurveParsers_AdversarialCorpus_StayBounded()
    {
        var findings = new List<string>();
        foreach (var json in BuildCurveCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "CurveDensify",
                Input = json,
                Act = () => DensifyCurveArray(json),
                IsExpected = static ex => ex is ArgumentException or JsonException
            }, findings);
        }

        foreach (var text in BuildGeometryCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "GeoServicesGeometry",
                Input = text,
                Act = () => _ = GeoServicesGeometryParser.TryParseGeoServicesGeometry(text, null, out _, out _),
                IsExpected = static ex => ex is ArgumentException or FormatException or JsonException
            }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    [UnitTest]
    public void GeoServicesOrderByAndStats_AdversarialCorpus_StayBounded()
    {
        var resource = CreateSampleResource();
        var findings = new List<string>();
        foreach (var input in BuildOrderByCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "OrderBy",
                Input = input,
                Act = () => _ = CallerOrderByFields.ParseCallerOrderBy(input, resource),
                IsExpected = static ex => ex is InvalidOperationException or ArgumentException
            }, findings);
        }

        foreach (var input in BuildStatsCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "OutStatistics",
                Input = input,
                Act = () => _ = StatisticsSupport.ParseOutStatistics(input),
                IsExpected = static ex => ex is TransformInputException or ArgumentException or JsonException
            }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    [UnitTest]
    public void ODataParsers_AdversarialCorpus_StayBounded()
    {
        var findings = new List<string>();
        var parser = new ODataFilterParser();
        ProbeODataExpressions(parser, findings);
        ProbeODataApplyAndPaths(findings);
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

    [UnitTest]
    public async Task WkbWktGeoJsonParsers_AdversarialCorpus_StayBounded()
    {
        var findings = new List<string>();
        await ProbeWkbPayloadsAsync(findings);
        ProbeWktPayloads(findings);
        await ProbeGeoJsonPayloadsAsync(findings);
        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    [UnitTest]
    public void SoapXmlReader_AdversarialCorpus_RejectsCleanlyWithinBudget()
    {
        var findings = new List<string>();
        foreach (var xml in AdversarialInputGenerators.MaliciousXmlPayloads())
        {
            RunProbe(new ProbeCase
            {
                Label = "SoapRequestXml",
                Input = xml,
                Act = () => DrainSoapReader(xml),
                IsExpected = static ex => ex is XmlException or System.Xml.Schema.XmlSchemaValidationException
            }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    [UnitTest]
    public void McpJsonRpc_AdversarialBatchAndSurrogates_RejectCleanly()
    {
        var findings = new List<string>();
        var httpContext = new DefaultHttpContext();
        foreach (var json in BuildMcpJsonRpcCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "McpModernProtocol.AppliesTo",
                Input = json,
                Act = () =>
                {
                    using var doc = JsonDocument.Parse(json);
                    _ = McpModernProtocol.AppliesTo(httpContext, doc.RootElement);
                    _ = McpEndpointExtensions.ResponseIdForEarlyError(doc.RootElement);
                },
                IsExpected = static ex => ex is JsonException or ArgumentException
            }, findings);
        }

        findings.Should().BeEmpty(string.Join("\n", findings));
    }

    private static void ProbeODataExpressions(ODataFilterParser parser, List<string> findings)
    {
        foreach (var input in BuildODataFilterCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "ODataFilter",
                Input = input,
                Act = () => _ = parser.Parse(input),
                IsExpected = static ex => ex is ODataFilterParseException or ArgumentException
            }, findings);
            RunProbe(new ProbeCase
            {
                Label = "ODataOrderBy",
                Input = input,
                Act = () => _ = parser.ParseOrderExpression(input),
                IsExpected = static ex => ex is ODataFilterParseException or ArgumentException
            }, findings);
        }
    }

    private static void ProbeODataApplyAndPaths(List<string> findings)
    {
        foreach (var input in BuildODataApplyCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "ODataApply",
                Input = input,
                Act = () =>
                {
                    foreach (var seg in ODataAggregationHandler.SplitApplyTransforms(input))
                    {
                        _ = ODataAggregationHandler.ParseApplyExpression(seg);
                    }
                },
                IsExpected = static ex => ex is ArgumentException
            }, findings);
        }

        foreach (var input in BuildODataPathCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "ODataPath",
                Input = input,
                Act = () => _ = ODataPathParser.TryParse(input, out _, out _),
                IsExpected = static ex => ex is ArgumentException
            }, findings);
        }
    }

    private static async Task ProbeWkbPayloadsAsync(List<string> findings)
    {
        foreach (var payload in BuildWkbCorpus())
        {
            var hex = Convert.ToHexString(payload.AsSpan(0, Math.Min(32, payload.Length)));
            await RunAsyncProbe(new AsyncProbeCase
            {
                Label = "WkbFormatReader",
                Input = hex,
                Act = async () => await DrainWkbStreamAsync(payload),
                IsExpected = static ex => ex is InvalidDataException or ArgumentException
            }, findings);
            RunProbe(new ProbeCase
            {
                Label = "WkbToSkiaConverter",
                Input = hex,
                Act = () =>
                {
                    var result = WkbToSkiaConverter.Convert(payload, static (x, y) => new SKPoint((float)x, (float)y));
                    result.Path?.Dispose();
                },
                IsExpected = static ex => ex is InvalidDataException or ArgumentException
            }, findings);
        }
    }

    private static void ProbeWktPayloads(List<string> findings)
    {
        foreach (var wkt in BuildWktCorpus())
        {
            RunProbe(new ProbeCase
            {
                Label = "GeometryValueParser",
                Input = wkt,
                Act = () => _ = GeometryValueParser.TryParse(wkt, new WKTReader(), GeometryValueParser.CreateWkbReader()),
                IsExpected = static ex => ex is ArgumentException or FormatException or ParseException
            }, findings);
        }
    }

    private static async Task ProbeGeoJsonPayloadsAsync(List<string> findings)
    {
        var reader = new StreamingGeoJsonReader(new ImportLimits { MaxMemoryBytes = 1024 * 1024, MaxSingleFeatureBytes = 64 * 1024 });
        foreach (var json in BuildGeoJsonCorpus())
        {
            await RunAsyncProbe(new AsyncProbeCase
            {
                Label = "StreamingGeoJsonReader",
                Input = json,
                Act = async () =>
                {
                    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                    _ = await reader.ValidateAsync(stream, CancellationToken.None);
                },
                IsExpected = static ex => ex is InvalidDataException or ArgumentException or JsonException
            }, findings);
        }
    }

    private static void DensifyCurveArray(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            _ = CurveGeometryConverter.Densify(doc.RootElement.EnumerateArray().ToArray(), 1024);
        }
    }

    private static async Task DrainWkbStreamAsync(byte[] payload)
    {
        using var stream = new MemoryStream(payload);
        var count = 0;
        await foreach (var _ in WkbFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            count++;
        }

        count.Should().BeGreaterThanOrEqualTo(0);
    }

    private static void DrainSoapReader(string xml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        using var reader = SoapRequestXml.CreateReader(stream, 1_048_576);
        var nodes = 0;
        while (reader.Read())
        {
            nodes++;
        }

        nodes.Should().BeGreaterThanOrEqualTo(0);
    }

    private static void RunProbe(ProbeCase probe, List<string> findings)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            probe.Act();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!probe.IsExpected(ex))
            {
                findings.Add($"[{probe.Label}] Unexpected {ex.GetType().Name}: {ex.Message} | input={Clip(probe.Input)}");
            }
        }
        finally
        {
            sw.Stop();
            if (sw.Elapsed > MaxSingleCallDuration)
            {
                findings.Add($"[{probe.Label}] Slow ({sw.ElapsedMilliseconds}ms) | input={Clip(probe.Input)}");
            }
        }
    }

    private static async Task RunAsyncProbe(AsyncProbeCase probe, List<string> findings)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await probe.Act();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!probe.IsExpected(ex))
            {
                findings.Add($"[{probe.Label}] Unexpected {ex.GetType().Name}: {ex.Message} | input={Clip(probe.Input)}");
            }
        }
        finally
        {
            sw.Stop();
            if (sw.Elapsed > MaxSingleCallDuration)
            {
                findings.Add($"[{probe.Label}] Slow ({sw.ElapsedMilliseconds}ms) | input={Clip(probe.Input)}");
            }
        }
    }

    private static void CheckRejectsNonFinite(NonFiniteCase probe, List<string> findings)
    {
        try
        {
            if (HasNonFiniteNumber(probe.Parse()))
            {
                findings.Add($"[{probe.Label}] ACCEPTED non-finite literal | input={Clip(probe.Input)}");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or Fes20ParseException or ODataFilterParseException)
        {
            // Expected rejection.
        }
        catch (Exception ex)
        {
            findings.Add($"[{probe.Label}] Unexpected {ex.GetType().Name}: {ex.Message} | input={Clip(probe.Input)}");
        }
    }

    private static bool HasNonFiniteNumber(FilterExpression expr)
    {
        var stack = new Stack<FilterExpression>();
        stack.Push(expr);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Literal { Type: LiteralType.Number, Value: double d } && !double.IsFinite(d))
            {
                return true;
            }

            foreach (var child in FilterExpressionNormalizer.EnumerateChildren(current))
            {
                stack.Push(child);
            }
        }

        return false;
    }

    private static string Clip(string text)
        => text.Length <= 100 ? text.Replace("\0", "\\0") : text[..100].Replace("\0", "\\0") + "...";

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

    private static List<string> BuildCurveCorpus() =>
    [
        """[[0,0],{"c":[[1e200,0],[1e200,1]]}]""",
        """[[0,0,10],{"c":[[1e200,0,20],[1e200,1,15]]}]""",
        """[[0,0],{"c":[[1,0],[NaN,1]]}]""",
        """[[0,0],{"a":[[1,0],[0,0],0,0,0,1e308,1e-308]}]""",
        """[[0,0],{"a":[[1,0],[0,0],0,0,0,1e-308,1e-308]}]""",
        """[[0,0],{"b":[[1e308,0],[1e308,1e308],[-1e308,-1e308]]}]""",
        """[[0,0],{"c":[]}]""",
        """[{"c":[[1,0],[0.5,0.5]]}]""",
        "[" + string.Join(",", Enumerable.Repeat("""[0,0]""", 2_000)) + "]"
    ];

    private static List<string> BuildGeometryCorpus()
    {
        var list = AdversarialInputGenerators.UnicodeAndControlPayloads().ToList();
        list.AddRange(
        [
            "NaN,0,1,1",
            "0,0,Infinity,1",
            "1,2",
            "1,2,3",
            "1,2,3,4,5",
            "{'x':1,'y':2}",
            "{\"x\":1e309,\"y\":0}",
            new string('{', 200) + new string('}', 200),
            "{\"rings\":[[[0,0],[1,0],[1,1],[0,0]]]}"
        ]);
        return list;
    }

    private static List<string> BuildOrderByCorpus()
    {
        var list = AdversarialInputGenerators.UnicodeAndControlPayloads().ToList();
        list.AddRange(
        [
            "name ASC, age DESC",
            "name ASC DESC",
            new string('a', 50_000),
            string.Join(",", Enumerable.Repeat("name", 5_000)),
            "name; DROP TABLE x"
        ]);
        return list;
    }

    private static List<string> BuildStatsCorpus()
    {
        var list = AdversarialInputGenerators.UnicodeAndControlPayloads().ToList();
        list.AddRange(
        [
            "{}",
            "[]",
            "null",
            """[{"statisticType":"sum","onStatisticField":"a","outStatisticFieldName":"s"}]""",
            """[{"statisticType":"sum","onStatisticField":"a","outStatisticFieldName":"s"},{"statisticType":"avg","onStatisticField":"a","outStatisticFieldName":"s"}]""",
            new string('[', 200) + new string(']', 200)
        ]);
        return list;
    }

    private static List<string> BuildODataFilterCorpus()
    {
        string[] seeds =
        [
            "name eq 'test'",
            "age gt 10 and status ne 'closed'",
            "contains(name, 'foo')",
            "not (a eq 1 or b eq 2)",
            "a in (1, 2, 3)",
            "geo.intersects(geom, geography'POLYGON((0 0, 1 0, 1 1, 0 1, 0 0))')"
        ];
        var list = AdversarialInputGenerators.MutatedCorpus(seeds, FuzzIterations).ToList();
        list.AddRange(AdversarialInputGenerators.UnicodeAndControlPayloads().Select(static u => $"name eq '{u}'"));
        list.AddRange(AdversarialInputGenerators.NonFiniteNumberTokens().Select(static n => $"a eq {n}"));
        list.Add(AdversarialInputGenerators.BuildNestedParens(200, "a eq 1"));
        list.Add(AdversarialInputGenerators.BuildChainedInfix("a", "add", 5_000));
        list.Add("a in (" + string.Join(",", Enumerable.Range(0, 2_100)) + ")");
        list.Add("substring(a)");
        list.Add("concat(a)");
        list.Add("now(1)");
        list.Add("contains(a)");
        list.Add("geography'" + AdversarialInputGenerators.BuildNestedWktCollection(80) + "'");
        return list;
    }

    private static List<string> BuildODataApplyCorpus()
    {
        var list = AdversarialInputGenerators.UnicodeAndControlPayloads().ToList();
        list.AddRange(
        [
            "groupby((" + new string('a', 4000) + "))",
            "groupby((" + string.Join(" ", Enumerable.Repeat("a", 500)) + "),aggregate(" + new string('x', 500) + "))",
            "aggregate(" + new string(' ', 3000) + "a with sum as b)",
            "filter(" + new string('(', 200) + "a eq 1" + new string(')', 200) + ")",
            string.Join("/", Enumerable.Repeat("filter(a eq 1)", 200)),
            new string('\'', 4000),
            new string('a', 5000)
        ]);
        return list;
    }

    private static List<string> BuildODataPathCorpus()
    {
        var list = AdversarialInputGenerators.UnicodeAndControlPayloads().ToList();
        list.AddRange(
        [
            "Layers(99999999999999999999)",
            "Layers(1)/Features(99999999999999999999999999)",
            "Features(LayerId=1,ObjectId=2,LayerId=3)",
            "Layers(" + new string('1', 1000) + ")/Features(" + new string('2', 1000) + ")",
            "Features(" + new string(',', 1000) + ")"
        ]);
        return list;
    }

    private static List<byte[]> BuildWkbCorpus()
    {
        var list = AdversarialInputGenerators.BoundaryWkbPayloads().ToList();
        var random = new Random(AdversarialInputGenerators.DefaultSeed);
        for (var i = 0; i < 150; i++)
        {
            var bytes = new byte[random.Next(0, 64)];
            random.NextBytes(bytes);
            if (bytes.Length > 0)
            {
                bytes[0] = (byte)random.Next(0, 3);
            }

            list.Add(bytes);
        }

        return list;
    }

    private static List<string> BuildWktCorpus()
    {
        var list = AdversarialInputGenerators.UnicodeAndControlPayloads().ToList();
        list.AddRange(
        [
            AdversarialInputGenerators.BuildNestedWktCollection(40),
            AdversarialInputGenerators.BuildNestedWktCollection(200),
            "SRID=4326;" + AdversarialInputGenerators.BuildNestedWktCollection(80),
            "SRID=999999999999;POINT(0 0)",
            "POINT(NaN Infinity)",
            "POLYGON((0 0, 1 0, 1 1))",
            "0101000000" + new string('F', 64),
            new string('(', 500) + "0 0" + new string(')', 500)
        ]);
        return list;
    }

    private static List<string> BuildGeoJsonCorpus()
    {
        var list = AdversarialInputGenerators.UnicodeAndControlPayloads().ToList();
        list.AddRange(
        [
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[1e309,0]},"properties":{}}]}""",
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1]]]},"properties":{}}]}""",
            "{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"geometry\":null,\"properties\":{\"a\":" + new string('[', 120) + new string(']', 120) + "}}]}",
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"x":"\uD800"}}]}"""
        ]);
        return list;
    }

    private static string[] BuildMcpJsonRpcCorpus() =>
    [
        """{"jsonrpc":"2.0","id":1,"method":"\uD800"}""",
        """[{"jsonrpc":"2.0","id":1,"method":"\uD800"}]""",
        """{"jsonrpc":"2.0","id":"\uD800","method":"tools/list"}""",
        """[{"jsonrpc":"2.0","id":1,"method":"initialize"}]""",
        """[1,null,true,"str",[],{}]""",
        new string('[', 60) + new string(']', 60),
        """{"jsonrpc":"2.0","id":1.5,"method":"tools/list"}""",
        """{"jsonrpc":"2.0","id":1e309,"method":"tools/list"}"""
    ];

    private static MetadataV2Object CreateSampleResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "sample" },
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        SchemaFields =
        [
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "age", Type = MetadataV2FieldType.Integer }
        ]
    };
}

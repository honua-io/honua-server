// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using System.Xml;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Core.Queries.Filters.OData;
using Honua.Protocols.GeoServices.Soap;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.PropertyBased;
using Microsoft.AspNetCore.Http;
using static Honua.Server.Tests.Security.AdversarialProbeRunner;

namespace Honua.Server.Tests.Security;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class AdversarialODataAndProtocolFuzzTests
{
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
}

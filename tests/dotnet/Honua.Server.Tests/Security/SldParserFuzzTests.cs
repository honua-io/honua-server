// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using System.Xml.Linq;
using Honua.Server.Features.Styling.Sld;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Fuzzing;

namespace Honua.Server.Tests.Security;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class SldParserFuzzTests
{
    private const int Iterations = 10_000;

    [UnitTest]
    public void SldExpressionParser_ChangedExpressions_AreReadOrRefusedWithoutNonFiniteNumbers()
    {
        string[] seeds =
        [
            "<CssParameter name=\"fill\"><Literal>#ff0000</Literal></CssParameter>",
            "<CssParameter><PropertyName>color</PropertyName></CssParameter>",
            "<SvgParameter><Recode fallbackValue=\"#000\"><LookupValue><PropertyName>k</PropertyName></LookupValue><MapItem><Data>a</Data><Value>#111</Value></MapItem></Recode></SvgParameter>",
            "<SvgParameter><Categorize thresholdsBelongTo=\"succeeding\"><LookupValue><PropertyName>v</PropertyName></LookupValue><Value>#000</Value><Threshold>10</Threshold><Value>#fff</Value></Categorize></SvgParameter>",
            "<SvgParameter><Interpolate mode=\"linear\" method=\"color\"><LookupValue><PropertyName>v</PropertyName></LookupValue><InterpolationPoint><Data>0</Data><Value>#000</Value></InterpolationPoint><InterpolationPoint><Data>100</Data><Value>#fff</Value></InterpolationPoint></Interpolate></SvgParameter>",
            "<CssParameter><Function name=\"Recode\"><PropertyName>k</PropertyName><Literal>a</Literal><Literal>#111</Literal></Function></CssParameter>",
            "<CssParameter><Function name=\"Categorize\"><PropertyName>v</PropertyName><Literal>#000</Literal><Literal>NaN</Literal><Literal>#fff</Literal><Literal>preceding</Literal></Function></CssParameter>",
            "<CssParameter><Function name=\"Interpolate\"><PropertyName>v</PropertyName><Literal>0</Literal><Literal>#000</Literal><Literal>1e400</Literal><Literal>#fff</Literal><Literal>linear</Literal><Literal>color</Literal></Function></CssParameter>"
        ];
        string[] tokens = ["NaN", "Infinity", "1e400", "<Literal/>", "<Threshold>NaN</Threshold>", "<Function name=\"Categorize\"/>", "\0"];
        var mutator = new FuzzMutator(new Random(20260421), tokens, "<>/=\"'0123456789+-eE \n");
        var expressions = new FuzzTarget("SldExpression", typeof(XmlException));
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var xml = mutator.Next(seeds, i);
            findings.Check(expressions, xml, () =>
            {
                var expression = SldExpressionParser.ParseValueExpression(XElement.Parse(xml), new SldDiagnosticContext([], "fuzz"), "fill");
                if (NumbersOf(expression).Any(number => !double.IsFinite(number)))
                {
                    findings.Record("SldExpression:non-finite", xml);
                }

                return expression is not null;
            });
        });

        findings.AssertEmpty();
    }

    [UnitTest]
    public void SldLikeFilterConverter_ChangedPatterns_AreConverted()
    {
        string[] seeds = ["abc", "*abc*", "a*b*c*d*e*f*g*h", "a?b?c", "*?", "\\*\\?\\\\", "", "****", "????"];
        var mutator = new FuzzMutator(new Random(20260504), ["*", "?", "\\", "NaN", "\0"], "*?\\abc0123456789 \n");
        var patterns = new FuzzTarget("SldLike");
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var pattern = mutator.Next(seeds, i);
            findings.Check(patterns, pattern, () =>
            {
                var like = new SldFilterLike
                {
                    PropertyName = "name",
                    Pattern = pattern,
                    WildCard = '*',
                    SingleChar = '?',
                    EscapeChar = '\\',
                    MatchCase = i % 2 == 0 ? SldMatchCase.Sensitive : SldMatchCase.Insensitive
                };
                return SldLikeFilterConverter.Convert(like, new SldDiagnosticContext([], "fuzz")) is not null;
            });
        });

        findings.AssertEmpty();
    }

    private static IEnumerable<double> NumbersOf(object? expression) => expression switch
    {
        SldCategorizeExpression categorize => categorize.Steps.Select(static step => step.Threshold),
        SldInterpolateExpression interpolate => interpolate.Points.Select(static point => point.Data),
        _ => []
    };
}

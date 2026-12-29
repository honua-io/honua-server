// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Server.Features.Styling.Sld;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Security;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class Round2SldParserFuzzTests
{
    private const int Iterations = 10_000;

    [UnitTest]
    public void SldExpressionFunctionAndLike_SeededAdversarialFuzz_NeverCrashOrLeakNonFinite()
    {
        var rng = new Random(20260421);
        string[] xmlSeeds =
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
        string[] likeSeeds = ["abc", "*abc*", "a*b*c*d*e*f*g*h", "a?b?c", "*?", "\\*\\?\\\\", "", "****", "????"];
        var findings = new FindingsLog();

        for (var i = 0; i < Iterations; i++)
        {
            findings.Iteration = i;
            var xml = i < xmlSeeds.Length ? xmlSeeds[i] : Mutate(rng, xmlSeeds[i % xmlSeeds.Length]);
            ProbeSldXml(xml, findings);

            var pattern = i < likeSeeds.Length ? likeSeeds[i] : Mutate(rng, likeSeeds[i % likeSeeds.Length]);
            ProbeSldLike(pattern, findings);
        }

        findings.AssertEmpty();
    }

    private static void ProbeSldXml(string xml, FindingsLog findings)
    {
        try
        {
            var element = XElement.Parse(xml);
            var ctx = new SldDiagnosticContext([], "fuzz");
            var expr = SldExpressionParser.ParseValueExpression(element, ctx, "fill");
            if (expr is SldCategorizeExpression cat && cat.Steps.Any(s => !double.IsFinite(s.Threshold)))
            {
                findings.Record("SldCategorize:non-finite", xml);
            }

            if (expr is SldInterpolateExpression interp && interp.Points.Any(p => !double.IsFinite(p.Data)))
            {
                findings.Record("SldInterpolate:non-finite", xml);
            }
        }
        catch (XmlException)
        {
            // Expected rejection on malformed XML.
        }
        catch (Exception ex)
        {
            findings.Record($"SldExpr:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | {Truncate(xml)}");
        }
    }

    private static void ProbeSldLike(string pattern, FindingsLog findings)
    {
        try
        {
            var like = new SldFilterLike
            {
                PropertyName = "name",
                Pattern = pattern,
                WildCard = '*',
                SingleChar = '?',
                EscapeChar = '\\',
                MatchCase = (findings.Iteration & 1) == 0 ? SldMatchCase.Sensitive : SldMatchCase.Insensitive
            };
            var ctx = new SldDiagnosticContext([], "fuzz");
            _ = SldLikeFilterConverter.Convert(like, ctx);
        }
        catch (Exception ex)
        {
            findings.Record($"SldLike:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | {Truncate(pattern)}");
        }
    }

    private static string Mutate(Random rng, string seed)
    {
        var sb = new StringBuilder(seed);
        var ops = rng.Next(1, 5);
        for (var i = 0; i < ops; i++)
        {
            switch (rng.Next(4))
            {
                case 0 when sb.Length > 0:
                    var pos = rng.Next(sb.Length);
                    sb.Remove(pos, Math.Min(rng.Next(1, 4), sb.Length - pos));
                    break;
                case 1:
                    string[] bad = ["NaN", "Infinity", "1e400", "<Literal/>", "<Threshold>NaN</Threshold>", "*", "?", "\\", "<Function name=\"Categorize\"/>", "\0"];
                    sb.Insert(rng.Next(sb.Length + 1), bad[rng.Next(bad.Length)]);
                    break;
                case 2 when sb.Length > 0:
                    sb[rng.Next(sb.Length)] = "<>/=\"'*?\\0123456789+-eE \n"[rng.Next(24)];
                    break;
                default:
                    if (sb.Length > 0)
                    {
                        sb.Length = rng.Next(0, sb.Length);
                    }

                    break;
            }
        }

        return sb.ToString();
    }

    private static string Truncate(string s) => s.Length <= 120 ? s : s[..120];

    private sealed class FindingsLog
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
        public int Iteration { get; set; }

        public void Record(string key, string detail)
        {
            if (_items.Count < 20)
            {
                _items.TryAdd(key, $"iter={Iteration}: {detail}");
            }
        }

        public void AssertEmpty() => _items.Should().BeEmpty(string.Join("\n", _items.Select(kv => $"{kv.Key}: {kv.Value}")));
    }
}

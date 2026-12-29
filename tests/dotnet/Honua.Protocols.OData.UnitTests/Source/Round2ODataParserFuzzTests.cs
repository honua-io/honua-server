// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TestProtocols = Honua.TestKit.Constants.ProtocolNames;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Protocol(TestProtocols.ODataV4)]
public sealed class Round2ODataParserFuzzTests
{
    private const int Iterations = 12_000;

    private static readonly MetadataV2Object FuzzResource = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "resource:fuzz", Name = "fuzz" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "score", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Nullable = true }
        ]
    };

    private static readonly string[] OrderSeeds = ["name asc", "score desc, name asc", "name invalid", "123 asc", ",", "name asc extra", "a b c"];
    private static readonly string[] SelectSeeds = ["*", "name,score", "ObjectId,Geometry", "missing,name", ",,,", "doubleScore"];
    private static readonly string[] ComputeSeeds = ["score mul 2 as doubleScore", "floor(score add 1e400) as f", "score div 0 as z", "a as b, c as b"];
    private static readonly string[] PathSeeds = ["Layers", "Features", "Layers(1)/Features(2)/$value", "Features(LayerId=1,ObjectId=2)/$ref", "Features(1,2)", "/odata/Layers(0)/Features"];
    private static readonly string[] SearchSeeds = ["alpha AND beta", "\"hello world\" OR NOT gamma", "((a OR b) AND c)", "\"unclosed", "a OR b OR c", "NOT NOT a", "()"];
    private static readonly string[] SkipSeeds = ["0", "-1", "k12|deadbeef", "abc", "==", "k", "MQ=="];
    private static readonly string[] DecSeeds = ["0", "-001.2500", "+1.5", "--1", "1.2.3", ".", "-0.000", "9999999999999999999999999999999999.12345"];

    [UnitTest]
    public async Task ODataOrderBySelectAndAdapter_SeededAdversarialFuzz_NeverCrashes()
    {
        var rng = new Random(20260416);
        var filterService = Substitute.For<IFilterExpressionService>();
        var adapter = new ODataQueryParameterAdapter(
            filterService,
            Options.Create(new ODataOptions()),
            NullLogger<ODataQueryParameterAdapter>.Instance);
        var findings = new FindingsLog();

        for (var i = 0; i < Iterations; i++)
        {
            findings.Iteration = i;
            var query = new ODataQueryParameters
            {
                OrderBy = Pick(rng, OrderSeeds, i),
                Select = Pick(rng, SelectSeeds, i),
                Compute = Pick(rng, ComputeSeeds, i),
                Top = rng.Next(-5, 50000),
                Skip = rng.Next(-5, 100)
            };
            await ProbeAdapterAndComputeAsync(adapter, query, findings);
        }

        findings.AssertEmpty();
    }

    [UnitTest]
    public void ODataPathSearchSkipTokenTokenizerDecimal_SeededAdversarialFuzz_NeverCrashes()
    {
        var rng = new Random(20260417);
        var scope = new ODataSkipTokenScope(null, "disc", null);
        var findings = new FindingsLog();

        for (var i = 0; i < Iterations; i++)
        {
            findings.Iteration = i;
            ProbePathSearchAndTokens(rng, scope, findings);
        }

        findings.AssertEmpty();
    }

    private static async Task ProbeAdapterAndComputeAsync(
        ODataQueryParameterAdapter adapter,
        ODataQueryParameters query,
        FindingsLog findings)
    {
        try
        {
            _ = await adapter.ConvertAsync(query, FuzzResource, CancellationToken.None);
        }
        catch (Exception ex)
        {
            findings.Record($"ODataAdapter:{ex.GetType().Name}", ex.Message);
        }

        try
        {
            var compute = query.Compute ?? string.Empty;
            if (ODataComputeService.TryParse(compute, out var exprs, out _))
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["score"] = 1e308 };
                foreach (var expr in exprs)
                {
                    var val = ODataComputeService.Evaluate(row, expr);
                    if (val.HasValue && !double.IsFinite(val.Value))
                    {
                        findings.Record("ODataCompute:non-finite", compute);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            findings.Record($"ODataCompute:{ex.GetType().Name}", $"{ex.Message} | {Truncate(query.Compute ?? string.Empty)}");
        }
    }

    private static void ProbePathSearchAndTokens(Random rng, ODataSkipTokenScope scope, FindingsLog findings)
    {
        var i = findings.Iteration;
        var p = Pick(rng, PathSeeds, i);
        findings.Run("ODataPath", p, () => _ = ODataPathParser.TryParse(p, out _, out _));

        ProbeSearch(Pick(rng, SearchSeeds, i), findings);

        var t = Pick(rng, SkipSeeds, i);
        findings.Run("ODataSkipToken", t, () =>
        {
            _ = ODataSkipTokenService.IsKeysetToken(t);
            _ = ODataSkipTokenService.DecodeKeyset(t, scope);
            _ = ODataSkipTokenService.TryDecode(t, "a eq 1", "name asc", "disc", out _, out _);
        });

        var tok = Mutate(rng, "a('x,y'),b(c(1,2)),'it''s'");
        findings.Run("ODataTokenizer", tok, () =>
        {
            _ = ODataQueryTokenizer.SplitTopLevel(tok);
            _ = ODataParsingUtilities.HasEmptyCommaSeparatedToken(tok);
            _ = ODataParsingUtilities.TryParseOptionalInt(tok, "$top", out _, out _);
            _ = ODataParsingUtilities.TryParseOptionalBool(tok, "$count", out _, out _);
        });

        var dec = Pick(rng, DecSeeds, i);
        findings.Run("ODataDecimalText", dec, () =>
        {
            var parsed = ODataDecimalText.Parse(dec);
            if (parsed is not null)
            {
                _ = parsed.CompareTo(parsed);
                _ = parsed.ToString();
            }
        });
    }

    private static string Pick(Random rng, string[] seeds, int iteration)
        => iteration < seeds.Length ? seeds[iteration] : Mutate(rng, seeds[iteration % seeds.Length]);

    private static void ProbeSearch(string search, FindingsLog findings)
    {
        try
        {
            _ = ODataSearchService.ParseSearchExpression(search);
        }
        catch (ArgumentException)
        {
            // Expected rejection on malformed $search expression.
        }
        catch (Exception ex)
        {
            findings.Record($"ODataSearch:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | {Truncate(search)}");
        }
    }

    private static string Mutate(Random rng, string seed)
    {
        var sb = new StringBuilder(seed);
        var ops = rng.Next(1, 5);
        for (var i = 0; i < ops; i++)
        {
            switch (rng.Next(5))
            {
                case 0 when sb.Length > 0:
                    var pos = rng.Next(sb.Length);
                    sb.Remove(pos, Math.Min(rng.Next(1, 4), sb.Length - pos));
                    break;
                case 1:
                    string[] bad = ["AND", "OR", "NOT", "(", ")", "\"", "'", ",", "=", "$ref", "$value", "NaN", "1e400", "\0", "\ud800"];
                    sb.Insert(rng.Next(sb.Length + 1), bad[rng.Next(bad.Length)]);
                    break;
                case 2 when sb.Length > 0:
                    sb[rng.Next(sb.Length)] = "()=,/'\"+-0123456789. $aA\t\n"[rng.Next(26)];
                    break;
                case 3 when sb.Length > 0:
                    sb.Length = rng.Next(0, sb.Length);
                    break;
                default:
                    if (sb.Length < 512)
                    {
                        sb.Append(" OR a");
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

        public void Run(string label, string input, Action act)
        {
            try
            {
                act();
            }
            catch (Exception ex)
            {
                Record($"{label}:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | {Truncate(input)}");
            }
        }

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

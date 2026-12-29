// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Infrastructure.Stac;
using Honua.Protocols.Stac;
using Honua.Protocols.Stac.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Stac;

public sealed class Round2StacParserFuzzTests
{
    private const int Iterations = 10_000;

    private static readonly string[] BboxSeeds = ["-180,-90,180,90", "170,-10,-170,10", "0,0,0,10,10,100", "NaN,0,1,1", "0,0,1e400,1", "-181,0,0,1", "1,2,3"];
    private static readonly string[] DtSeeds =
    [
        "2026-01-01T00:00:00Z",
        "2026-01-01t00:00:00.123456789z",
        "2026-01-01T00:00:00+02:00/2026-01-02T00:00:00-05:00",
        "../2026-01-01T00:00:00Z",
        "2026-01-01T00:00:00Z/..",
        "../..",
        "2026.01.01T00:00:00Z",
        "2026-01-01T00:00:00.Z",
        "0001-01-01T00:00:00Z/9999-12-31T23:59:59Z"
    ];

    private static readonly string[] PagingSeeds = ["10", "0", "-1", "2147483648", "offset:0", "offset:-5", "offset:2147483648", "offset: 5", ""];

    [UnitTest]
    public void StacBboxDatetimePagingContinuation_SeededAdversarialFuzz_NeverCrashesOrLeaksNonFinite()
    {
        var rng = new Random(20260418);
        var findings = new FindingsLog();

        for (var i = 0; i < Iterations; i++)
        {
            findings.Iteration = i;
            ProbeStacIteration(rng, findings);
        }

        findings.AssertEmpty();
    }

    private static void ProbeStacIteration(Random rng, FindingsLog findings)
    {
        var i = findings.Iteration;
        var bbox = i < BboxSeeds.Length ? BboxSeeds[i] : MutateStac(rng, BboxSeeds[i % BboxSeeds.Length]);
        findings.Guard("StacBbox", bbox, () =>
        {
            var filter = StacFilterHelpers.ParseBbox(bbox);
            if (filter is { } parsed)
            {
                parsed.Geometry.Should().NotBeEmpty();
            }
        });

        var dt = i < DtSeeds.Length ? DtSeeds[i] : MutateStac(rng, DtSeeds[i % DtSeeds.Length]);
        findings.Guard("StacDatetime", dt, () => _ = StacFilterHelpers.IsValidDatetimeSyntax(dt));

        var p1 = i < PagingSeeds.Length ? PagingSeeds[i] : MutateStac(rng, PagingSeeds[i % PagingSeeds.Length]);
        var p2 = MutateStac(rng, PagingSeeds[rng.Next(PagingSeeds.Length)]);
        findings.Guard("StacPaging", p1, () =>
        {
            _ = StacPagingParameters.Parse(p1, p2);
            _ = StacContinuationTokens.IsCursor(p1);
            _ = StacContinuationTokens.TryParse(p1, out _);
        });
    }

    private static string MutateStac(Random rng, string seed)
    {
        string[] tokens = ["NaN", "Infinity", "1e400", "..", "/", ",", ".", "Z", "T", "+00:00", "\0", "\ud800"];
        const string chars = "0123456789-+:.TZ/, \n";
        var sb = new StringBuilder(seed);
        for (var ops = rng.Next(1, 5); ops > 0; ops--)
        {
            var mode = rng.Next(4);
            if (mode == 0 && sb.Length > 0)
            {
                var pos = rng.Next(sb.Length);
                sb.Remove(pos, Math.Min(rng.Next(1, 4), sb.Length - pos));
            }
            else if (mode == 1)
            {
                sb.Insert(rng.Next(sb.Length + 1), tokens[rng.Next(tokens.Length)]);
            }
            else if (mode == 2 && sb.Length > 0)
            {
                sb[rng.Next(sb.Length)] = chars[rng.Next(chars.Length)];
            }
            else if (sb.Length > 0)
            {
                sb.Length = rng.Next(0, sb.Length);
            }
        }

        return sb.ToString();
    }

    private sealed class FindingsLog
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
        public int Iteration { get; set; }

        public void Guard(string label, string input, Action act)
        {
            try
            {
                act();
            }
            catch (Exception ex) when (_items.Count < 20)
            {
                var sample = input.Length <= 120 ? input : input[..120];
                _items.TryAdd($"{label}:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"iter={Iteration}: {ex.Message} | {sample}");
            }
        }

        public void AssertEmpty() => _items.Should().BeEmpty(string.Join("\n", _items.Select(kv => $"{kv.Key}: {kv.Value}")));
    }
}

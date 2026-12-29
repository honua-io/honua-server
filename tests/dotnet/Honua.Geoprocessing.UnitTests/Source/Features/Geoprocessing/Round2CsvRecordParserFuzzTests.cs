// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed class Round2CsvRecordParserFuzzTests
{
    private const int Iterations = 10_000;

    [UnitTest]
    public void CsvRecordParser_SeededAdversarialFuzz_NeverCrashesOrHangs()
    {
        var rng = new Random(20260420);
        char[] delimiters = [',', ';', '\t', '|', '"'];
        string[] seeds =
        [
            "a,b,c\n1,2,3",
            "\uFEFF\"a\",\"b\"\"c\",\"d\ne\"\r\n1,2,3",
            "\"unclosed\nrow",
            "\"a\"trailing,b\n1,2",
            "  \"quoted\",  plain  \r1,2",
            "\"a\nb\"bad,c"
        ];
        var findings = new FindingsLog();

        for (var i = 0; i < Iterations; i++)
        {
            findings.Iteration = i;
            var body = i < seeds.Length ? seeds[i] : Mutate(rng, seeds[i % seeds.Length]);
            ProbeBody(body, delimiters[i % delimiters.Length], findings);
        }

        findings.AssertEmpty();
    }

    private static void ProbeBody(string body, char delimiter, FindingsLog findings)
    {
        try
        {
            var parser = new CsvRecordParser(body, delimiter);
            var rows = 0;
            while (parser.ReadNext(CancellationToken.None) is not null)
            {
                if (++rows > 5000)
                {
                    findings.Record("CsvRecordParser:infinite-loop", body);
                    break;
                }
            }
        }
        catch (TransformInputException)
        {
            // Expected rejection on unbalanced quote.
        }
        catch (Exception ex)
        {
            findings.Record($"CsvRecordParser:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | {Truncate(body)}");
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
                    string[] bad = ["\"", "\"\"", ",", ";", "\r", "\n", "\r\n", "\uFEFF", "\0", "\ud800"];
                    sb.Insert(rng.Next(sb.Length + 1), bad[rng.Next(bad.Length)]);
                    break;
                case 2 when sb.Length > 0:
                    sb[rng.Next(sb.Length)] = "\",;\t|\r\n ab\0"[rng.Next(11)];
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

        public void AssertEmpty()
            => _items.Should().BeEmpty(string.Join("\n", _items.Select(kv => $"{kv.Key}: {kv.Value}")));
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.OgcClassic;

public sealed class Round2WfsOgcParserFuzzTests
{
    private const int Iterations = 10_000;

    private static readonly MetadataV2Field[] Fields =
    [
        new MetadataV2Field { Name = "i", Type = MetadataV2FieldType.Integer },
        new MetadataV2Field { Name = "b", Type = MetadataV2FieldType.BigInteger },
        new MetadataV2Field { Name = "d", Type = MetadataV2FieldType.Double },
        new MetadataV2Field { Name = "f", Type = MetadataV2FieldType.Float },
        new MetadataV2Field { Name = "dec", Type = MetadataV2FieldType.Decimal },
        new MetadataV2Field { Name = "flag", Type = MetadataV2FieldType.Boolean },
        new MetadataV2Field { Name = "ts", Type = MetadataV2FieldType.TimestampOffset }
    ];

    private static readonly string[] ValSeeds = ["0", "-001.250", "+.5", ".", "INF", "+INF", "-INF", "NaN", "1e400", "true", "0", "2026-01-01T00:00:00", "2026-01-01T00:00:00.123456"];
    private static readonly string[] WfsJsonSeeds =
    [
        "{\"namespace\":{\"prefix\":\"app\",\"uri\":\"http://example.org/app\"},\"legacyEncoding\":{\"omitNullProperties\":true,\"hiddenFields\":[\"a\"],\"wfs10BoundedBy\":{\"srsName\":\"EPSG:4326\",\"coordinates\":\"0,0 1,1\"}}}",
        "{\"namespace\":{\"prefix\":\"xml\",\"uri\":\"/local/path\"},\"legacyEncoding\":{\"wfs10Schema\":\"<xs:schema/>\"}}"
    ];

    private static readonly string[] DimJsonSeeds =
    [
        "{\"dimensions\":[{\"name\":\"elevation\",\"units\":\"m\",\"extent\":\"0/100\"},{\"identifier\":\"band\",\"values\":[100,\"200\"]}]}",
        "{\"dimensions\":[{\"name\":\"time\",\"extent\":\"2020/2021\"},{\"identifier\":\"time\",\"values\":[\"a\"]}]}"
    ];

    private static readonly string[] BboxSeeds = ["0,0,10,10", "0,0,10,10,EPSG:4326", "1,2,3", "0,0,,10", "NaN,0,1,1"];

    [UnitTest]
    public void WfsLexicalDeclaredEncodingAndOgcDimensions_SeededAdversarialFuzz_NeverCrash()
    {
        var rng = new Random(20260419);
        var findings = new FindingsLog();

        for (var i = 0; i < Iterations; i++)
        {
            findings.Iteration = i;
            ProbeWfsAndDimensions(rng, findings);
        }

        findings.AssertEmpty();
    }

    private static void ProbeWfsAndDimensions(Random rng, FindingsLog findings)
    {
        var i = findings.Iteration;
        var rawVal = Pick(rng, ValSeeds, i);
        var field = Fields[i % Fields.Length];
        ProbeLexical(field, rawVal, findings);

        ProbeBbox(Pick(rng, BboxSeeds, i), findings);

        var wfsJson = Pick(rng, WfsJsonSeeds, i);
        ProbeExtension(new ExtensionProbe("wfs", wfsJson, "WfsDeclaredEncoding"), static r => _ = WfsDeclaredEncoding.Read(r), findings);

        var dimJson = Pick(rng, DimJsonSeeds, i);
        ProbeExtension(new ExtensionProbe("wms", dimJson, "WmsDimensions"), static r =>
        {
            _ = OgcClassicDeclaredDimensions.ReadWmsDimensions(r);
            _ = OgcClassicDeclaredDimensions.HasWmsTimeDimension(r);
        }, findings);
        ProbeExtension(new ExtensionProbe("wmts", dimJson, "WmtsDimensions"), static r =>
        {
            _ = OgcClassicDeclaredDimensions.ReadWmtsDimensions(r);
            _ = OgcClassicDeclaredDimensions.IsWmtsQueryable(r);
        }, findings);
    }

    private static string Pick(Random rng, string[] seeds, int i)
        => i < seeds.Length ? seeds[i] : Mutate(rng, seeds[i % seeds.Length]);

    private static void ProbeLexical(MetadataV2Field field, string rawVal, FindingsLog findings)
    {
        try
        {
            _ = WfsXsdLexicalValues.Parse(field, rawVal);
        }
        catch (Exception ex)
        {
            findings.Record($"WfsXsdLexical:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | {Truncate(rawVal)}");
        }
    }

    private static void ProbeBbox(string bbox, FindingsLog findings)
    {
        try
        {
            _ = Wfs20Handler.SplitBbox(bbox);
        }
        catch (Wfs20Handler.WfsQueryException)
        {
            // Expected rejection on invalid BBOX.
        }
        catch (Exception ex)
        {
            findings.Record($"WfsSplitBbox:{ex.GetType().Name}", $"{ex.Message} | {Truncate(bbox)}");
        }
    }

    private static void ProbeExtension(ExtensionProbe probe, Action<MetadataV2Object> invoke, FindingsLog findings)
    {
        try
        {
            using var doc = JsonDocument.Parse(probe.RawJson);
            var resource = new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "resource:fuzz", Name = "fuzz" },
                Extensions = ImmutableDictionary<string, JsonElement>.Empty.Add(probe.Key, doc.RootElement.Clone())
            };
            invoke(resource);
        }
        catch (JsonException)
        {
            // Expected rejection on malformed JSON.
        }
        catch (Exception ex)
        {
            findings.Record($"{probe.Label}:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | {Truncate(probe.RawJson)}");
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
                    string[] bad = ["INF", "-INF", "NaN", "1e400", "\0", "\u0001", "\ufffd", "xmlns", ":", "[]", "{}", "null"];
                    sb.Insert(rng.Next(sb.Length + 1), bad[rng.Next(bad.Length)]);
                    break;
                case 2 when sb.Length > 0:
                    sb[rng.Next(sb.Length)] = "0123456789+-.:T,{}[]\" \n"[rng.Next(23)];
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

    private readonly record struct ExtensionProbe(string Key, string RawJson, string Label);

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

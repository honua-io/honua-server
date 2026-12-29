// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

[Protocol(TestProtocols.FeatureServer)]
public sealed class Round2GeoServicesParserFuzzTests
{
    private const int Iterations = 12_000;

    [UnitTest]
    [Operation(Operations.Query)]
    public void DatumTransformationParser_SeededAdversarialFuzz_NeverCrashes()
    {
        var rng = new Random(20260414);
        string[] datumSeeds =
        [
            "1241", "-1", "0", "{\"wkid\":1241}",
            "{\"geoTransforms\":[{\"wkid\":1241,\"transformForward\":true}]}",
            "{\"geoTransforms\":[]}"
        ];
        var findings = new FindingsLog();

        for (var i = 0; i < Iterations; i++)
        {
            findings.Iteration = i;
            var dText = i < datumSeeds.Length ? datumSeeds[i] : Mutate(rng, datumSeeds[i % datumSeeds.Length]);
            ProbeDatumTransform(dText, findings);
        }

        findings.AssertEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void ImageServerMeasureAndCatalogIdParsers_SeededAdversarialFuzz_NeverCrashOrLeakNonFinite()
    {
        var rng = new Random(20260415);
        string[] measureTypes = ["esriGeometryPoint", "esriGeometryPolygon", "esriGeometryEnvelope", "unknown"];
        string[] measureSeeds =
        [
            "-157.8,21.3",
            "-157.8,21.3,garbage",
            "{\"x\":1,\"y\":2,\"z\":1e400}",
            "{\"xmin\":0,\"ymin\":0,\"xmax\":1,\"ymax\":1}",
            "{\"rings\":[[[0,0],[1,0],[1,1],[0,0]]]}",
            "{\"rings\":[[[0,0],[1,0],[1,1e400],[0,0]]]}"
        ];
        string[] idSeeds = ["[1,2,3]", "1,2,3", "[0,2147483647]", "-1,0,99999999999999999999", "[]", "[[1]]"];
        var findings = new FindingsLog();

        for (var i = 0; i < Iterations; i++)
        {
            findings.Iteration = i;
            var raw = i < measureSeeds.Length ? measureSeeds[i] : Mutate(rng, measureSeeds[i % measureSeeds.Length]);
            ProbeMeasure(raw, measureTypes[rng.Next(measureTypes.Length)], findings);

            var ids = i < idSeeds.Length ? idSeeds[i] : Mutate(rng, idSeeds[i % idSeeds.Length]);
            ProbeCatalogIds(ids, findings);
        }

        findings.AssertEmpty();
    }

    private static void ProbeDatumTransform(string text, FindingsLog findings)
    {
        try
        {
            _ = DatumTransformationParser.TryParse(text, out _, out _);
        }
        catch (Exception ex)
        {
            findings.Record($"DatumTransform:{ex.GetType().Name}", $"{ex.Message} | {Truncate(text)}");
        }
    }

    private static void ProbeMeasure(string raw, string geomType, FindingsLog findings)
    {
        try
        {
            var res = ImageServerMeasureGeometryParser.ParseGeometry(new MeasureGeometryInput
            {
                Raw = raw,
                GeometryType = geomType,
                ServiceSrid = 4326,
                ParameterName = "fromGeometry"
            });
            if (res.IsValid)
            {
                foreach (var pt in res.Geometry.Points)
                {
                    if (!double.IsFinite(pt.X) || !double.IsFinite(pt.Y) || (pt.Z.HasValue && !double.IsFinite(pt.Z.Value)))
                    {
                        findings.Record("MeasureGeom:non-finite", raw);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            findings.Record($"MeasureGeom:{ex.GetType().Name}", $"{ex.Message} | {Truncate(raw)}");
        }
    }

    private static void ProbeCatalogIds(string raw, FindingsLog findings)
    {
        try
        {
            _ = ImageServerCatalogIdParser.TryParseRasterIds(raw, out _, out _);
            _ = ImageServerCatalogIdParser.TryParseBandIds(raw, out _, out _);
        }
        catch (Exception ex)
        {
            findings.Record($"CatalogId:{ex.GetType().Name}", $"{ex.Message} | {Truncate(raw)}");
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
                    string[] bad = ["NaN", "Infinity", "-Infinity", "1e400", "null", "[]", "{}", "'", "\"", "\0", "\ufffd"];
                    sb.Insert(rng.Next(sb.Length + 1), bad[rng.Next(bad.Length)]);
                    break;
                case 2 when sb.Length > 0:
                    sb[rng.Next(sb.Length)] = "{}[](),:'\"+-0123456789eE \n"[rng.Next(26)];
                    break;
                case 3 when sb.Length > 0:
                    sb.Length = rng.Next(0, sb.Length);
                    break;
                default:
                    if (sb.Length < 512)
                    {
                        sb.Insert(0, "{");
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

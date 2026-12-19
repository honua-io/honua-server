// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Geometries;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.PropertyBased;
using NetTopologySuite.IO;
using SkiaSharp;
using static Honua.Server.Tests.Security.AdversarialProbeRunner;

namespace Honua.Server.Tests.Security;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class AdversarialGeometryAndGeoServicesFuzzTests
{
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
    public async Task WkbWktGeoJsonParsers_AdversarialCorpus_StayBounded()
    {
        var findings = new List<string>();
        await ProbeWkbPayloadsAsync(findings);
        ProbeWktPayloads(findings);
        await ProbeGeoJsonPayloadsAsync(findings);
        findings.Should().BeEmpty(string.Join("\n", findings));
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

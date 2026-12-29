// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Fuzzing;

public sealed class Round2ZarrMetadataFuzzTests
{
    private static readonly string[] DtSeeds =
    [
        "2020-01-01T00:00:00Z",
        "2020-01-01T00:00:00Z/2020-01-02T00:00:00Z",
        "../2020-01-02T00:00:00Z",
        "2020-01-01T00:00:00Z/..",
        "2020-01-01T00:00:00Z/2020-01-02T00:00:00Z/PT1H",
        "2020-01-01T00:00:00Z/2020-01-02T00:00:00Z/P99999999999D",
        "2020-01-01T00:00:00Z,2020-01-03T00:00:00Z",
        "../..",
        "0001-01-01T00:00:00Z/9999-12-31T23:59:59Z"
    ];

    private static readonly DateTimeOffset[] ExtremeDates =
    [
        DateTimeOffset.MinValue,
        DateTimeOffset.MaxValue,
        new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2500, 1, 1, 0, 0, 0, TimeSpan.Zero)
    ];

    private static readonly long[] StepCounts = [-1, 0, 1, 2, 10, 1_000_000, int.MaxValue, (long)int.MaxValue + 5, long.MaxValue];

    [UnitTest]
    public void ZarrFillValueAndPacking_SeededAdversarialFuzz_NeverCrashes()
    {
        var rng = new Random(20260410);
        string[] dtypes = ["<f4", "<f8", "<i1", "<i2", "<i4", "<i8", "<u1", "<u2", "<u4", "<u8", "|b1", "|u1", "<S4", ""];
        string[] jsonValues = ["0", "-1", "255", "1e400", "-1e400", "1.5", "\"NaN\"", "\"Infinity\"", "\"-Infinity\"", "\"0x7fc00000\"", "\"0x7ff8000000000000\"", "true", "false", "null", "[]", "{}"];
        var findings = new Round2FuzzFindings();

        for (var i = 0; i < Round2FuzzHelpers.ExtendedIterations; i++)
        {
            findings.Iteration = i;
            var dtype = dtypes[rng.Next(dtypes.Length)];
            var rawJson = i < jsonValues.Length ? jsonValues[i] : Round2FuzzHelpers.MutateString(rng, jsonValues[rng.Next(jsonValues.Length)]);
            if ((i & 1) == 0)
            {
                ProbeV3FillValue(rawJson, dtype, findings);
            }
            else
            {
                ProbeV2FillValue(rawJson, dtype, findings);
            }

            var attrsJson = Round2FuzzHelpers.MutateString(rng, "{\"scale_factor\":0.5,\"add_offset\":-10}");
            ProbeCfPacking(attrsJson, findings);
        }

        findings.AssertEmpty();
    }

    [UnitTest]
    public void ZarrTemporalIndexAndInterval_SeededAdversarialFuzz_NeverCrashesOrOverflows()
    {
        var rng = new Random(20260411);
        var findings = new Round2FuzzFindings();

        for (var i = 0; i < Round2FuzzHelpers.ExtendedIterations; i++)
        {
            findings.Iteration = i;
            var dt = i < DtSeeds.Length ? DtSeeds[i] : Round2FuzzHelpers.MutateString(rng, DtSeeds[rng.Next(DtSeeds.Length)]);
            ProbeTemporalInterval(dt, findings);
            ProbeCfTimeAxis(rng, findings);
        }

        findings.AssertEmpty();
    }

    private static void ProbeV2FillValue(string rawJson, string dtype, Round2FuzzFindings findings)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            _ = ZarrFillValueCodec.Parse(doc.RootElement, dtype, "arr", false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            findings.CheckNoMaskedBug("ZarrFillValue", ex);
        }
        catch (Exception ex)
        {
            findings.Record($"ZarrFillValue:{ex.GetType().Name}", $"{dtype}/{rawJson} -> {ex.Message}");
        }
    }

    private static void ProbeV3FillValue(string rawJson, string dtype, Round2FuzzFindings findings)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            _ = ZarrFillValueCodec.Parse(doc.RootElement, dtype, "arr", true);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            findings.CheckNoMaskedBug("ZarrFillValue", ex);
        }
        catch (Exception ex)
        {
            findings.Record($"ZarrFillValue:{ex.GetType().Name}", $"{dtype}/{rawJson} -> {ex.Message}");
        }
    }

    private static void ProbeCfPacking(string rawJson, Round2FuzzFindings findings)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var packing = ZarrCfPacking.Read(doc.RootElement, "arr");
            if (packing is not null && (!double.IsFinite(packing.ScaleFactor) || !double.IsFinite(packing.AddOffset)))
            {
                findings.Record("ZarrCfPacking:non-finite", rawJson);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            findings.CheckNoMaskedBug("ZarrCfPacking", ex);
        }
        catch (Exception ex)
        {
            findings.Record($"ZarrCfPacking:{ex.GetType().Name}", ex.Message);
        }
    }

    private static void ProbeTemporalInterval(string dt, Round2FuzzFindings findings)
    {
        try
        {
            _ = Iso8601TemporalIntervalParser.TryParseRange(dt, out _, out _, out _);
        }
        catch (Exception ex)
        {
            findings.Record($"Iso8601:{ex.GetType().Name}", $"{dt} -> {ex.Message}");
        }
    }

    private static void ProbeCfTimeAxis(Random rng, Round2FuzzFindings findings)
    {
        var start = ExtremeDates[rng.Next(ExtremeDates.Length)];
        var end = ExtremeDates[rng.Next(ExtremeDates.Length)];
        var stepCount = StepCounts[rng.Next(StepCounts.Length)];
        DateTimeOffset? reqStart = rng.Next(4) == 0 ? null : ExtremeDates[rng.Next(ExtremeDates.Length)];
        DateTimeOffset? reqEnd = rng.Next(4) == 0 ? null : (rng.Next(2) == 0 ? reqStart : ExtremeDates[rng.Next(ExtremeDates.Length)]);
        try
        {
            if (CfTimeAxisIndexer.TryResolveTimeIndexRange(start, end, stepCount, reqStart, reqEnd, out var low, out var high, out _))
            {
                if (low < 0 || high < low || high >= stepCount)
                {
                    findings.Record("CfTimeAxis:invalid-bounds", $"low={low} high={high} stepCount={stepCount}");
                }
            }
        }
        catch (Exception ex)
        {
            findings.Record($"CfTimeAxis:{ex.GetType().Name}", $"start={start:O} end={end:O} steps={stepCount} req=[{reqStart:O},{reqEnd:O}] -> {ex.Message}");
        }
    }
}

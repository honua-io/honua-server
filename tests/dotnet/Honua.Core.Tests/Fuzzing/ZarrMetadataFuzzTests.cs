// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;
using Honua.TestKit.Fuzzing;

namespace Honua.Core.Tests.Fuzzing;

public sealed class ZarrMetadataFuzzTests
{
    private const int Iterations = 10_000;
    private const string Alphabet = "[]{}\"',:;.- \t\n0123456789+eEnNaAiITZP/\0\ufffd";
    private static readonly string[] Tokens = ["NaN", "Infinity", "-Infinity", "1e400", "-1e400", "2147483648", "null", "..", "P1D", "\"\"", "[]"];
    private static readonly string[] DataTypes = ["<f4", "<f8", "<i1", "<i2", "<i4", "<i8", "<u1", "<u2", "<u4", "<u8", "|b1", "|u1", "<S4", ""];
    private static readonly string[] FillValues =
    [
        "0", "-1", "255", "1e400", "-1e400", "1.5", "\"NaN\"", "\"Infinity\"", "\"-Infinity\"", "\"0x7fc00000\"",
        "\"0x7ff8000000000000\"", "true", "false", "null", "[]", "{}"
    ];

    private static readonly string[] Packings = ["{\"scale_factor\":0.5,\"add_offset\":-10}"];
    private static readonly FuzzTarget FillValue = new("ZarrFillValue", typeof(JsonException), typeof(InvalidDataException));
    private static readonly FuzzTarget Packing = new("ZarrCfPacking", typeof(JsonException), typeof(InvalidDataException));
    private static readonly FuzzTarget Interval = new("Iso8601Interval");
    private static readonly FuzzTarget TimeAxis = new("CfTimeAxis");

    private static readonly string[] Intervals =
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
    public void ZarrFillValueAndPacking_ChangedAttributes_AreReadOrRefused()
    {
        var random = new Random(20260410);
        var mutator = new FuzzMutator(random, Tokens, Alphabet);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var fillValue = mutator.Next(FillValues, i);
            var dataType = DataTypes[random.Next(DataTypes.Length)];
            var isVersion3 = i % 2 == 0;
            findings.Check(FillValue, $"{dataType} {fillValue}", () =>
            {
                using var document = JsonDocument.Parse(fillValue);
                return ZarrFillValueCodec.Parse(document.RootElement, dataType, "arr", isVersion3) is not null;
            });
            CheckPacking(findings, mutator.Next(Packings, i));
        });

        findings.AssertEmpty();
    }

    [UnitTest]
    public void ZarrTimeIndexAndInterval_ChangedAndExtremeValues_StayWithinTheAxis()
    {
        var random = new Random(20260411);
        var mutator = new FuzzMutator(random, Tokens, Alphabet);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var interval = mutator.Next(Intervals, i);
            findings.Check(Interval, interval, () => Iso8601TemporalIntervalParser.TryParseRange(interval, out _, out _, out _));
            CheckTimeAxis(findings, random);
        });

        findings.AssertEmpty();
    }

    private static void CheckPacking(FuzzFindings findings, string attributes)
        => findings.Check(Packing, attributes, () =>
        {
            using var document = JsonDocument.Parse(attributes);
            var packing = ZarrCfPacking.Read(document.RootElement, "arr");
            if (packing is not null && (!double.IsFinite(packing.ScaleFactor) || !double.IsFinite(packing.AddOffset)))
            {
                findings.Record("ZarrCfPacking:non-finite", attributes);
            }

            return packing is not null;
        });

    private static void CheckTimeAxis(FuzzFindings findings, Random random)
    {
        var start = PickDate(random);
        var end = PickDate(random);
        var stepCount = StepCounts[random.Next(StepCounts.Length)];
        DateTimeOffset? requestedStart = random.Next(4) == 0 ? null : PickDate(random);
        DateTimeOffset? requestedEnd = random.Next(4) == 0 ? null : PickDate(random);
        var input = $"{start:O} to {end:O}, {stepCount} steps, requested {requestedStart:O} to {requestedEnd:O}";
        findings.Check(TimeAxis, input, () =>
        {
            var resolved = CfTimeAxisIndexer.TryResolveTimeIndexRange(
                start, end, stepCount, requestedStart, requestedEnd, out var low, out var high, out _);
            if (resolved && (low < 0 || high < low || high >= stepCount))
            {
                findings.Record("CfTimeAxis:invalid-bounds", $"{low} to {high}: {input}");
            }

            return resolved;
        });
    }

    private static DateTimeOffset PickDate(Random random) => ExtremeDates[random.Next(ExtremeDates.Length)];
}

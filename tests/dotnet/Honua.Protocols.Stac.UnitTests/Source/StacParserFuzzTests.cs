// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Stac;
using Honua.Protocols.Stac;
using Honua.Protocols.Stac.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Fuzzing;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.Stac;

public sealed class StacParserFuzzTests
{
    private const int Iterations = 10_000;

    private static readonly string[] BboxSeeds = ["-180,-90,180,90", "170,-10,-170,10", "0,0,0,10,10,100", "NaN,0,1,1", "0,0,1e400,1", "-181,0,0,1", "1,2,3"];
    private static readonly string[] DatetimeSeeds =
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

    private static readonly FuzzTarget Bbox = new("StacBbox");
    private static readonly FuzzTarget Datetime = new("StacDatetime");
    private static readonly FuzzTarget Continuation = new("StacContinuation");

    [UnitTest]
    public void StacSearchParameters_ChangedValues_AreReadOrRefusedWithoutNonFiniteCoordinates()
    {
        string[] tokens = ["NaN", "Infinity", "1e400", "..", "/", ",", ".", "Z", "T", "+00:00", "\0", "\ud800"];
        var mutator = new FuzzMutator(new Random(20260418), tokens, "0123456789-+:.TZ/, \n");
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            CheckBbox(findings, mutator.Next(BboxSeeds, i));

            var datetime = mutator.Next(DatetimeSeeds, i);
            findings.Check(Datetime, datetime, () => StacFilterHelpers.IsValidDatetimeSyntax(datetime));

            var limit = mutator.Next(PagingSeeds, i);
            var token = mutator.Next(PagingSeeds, i + PagingSeeds.Length);
            findings.Check(Continuation, $"limit={limit} token={token}", () =>
            {
                _ = StacPagingParameters.Parse(limit, token);
                _ = StacContinuationTokens.IsCursor(limit);
                return StacContinuationTokens.TryParse(limit, out _);
            });
        });

        findings.AssertEmpty();
    }

    private static void CheckBbox(FuzzFindings findings, string bbox)
        => findings.Check(Bbox, bbox, () =>
        {
            if (StacFilterHelpers.ParseBbox(bbox) is not { } filter)
            {
                return false;
            }

            var geometry = new WKBReader().Read(filter.Geometry.ToArray());
            if (geometry.IsEmpty || geometry.Coordinates.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
            {
                findings.Record("StacBbox:empty-or-non-finite", bbox);
            }

            return true;
        });
}

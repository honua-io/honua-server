// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Features.ProtocolParity;

public sealed record ParityCase(string Surface, string Layer, ParityQuery Query)
{
    public bool ReturnsFeatures => !Query.ExpectsError() && Query.ExpectedIds(ParityLayers.Get(Layer)).Count > 0;

    public bool OnElevatedLayer => ParityLayers.Get(Layer).HasZ;
}

// A known cross-protocol mismatch: the cases an open honua-server issue covers. Its cases run as skipped
// theory rows naming the issue; delete the entry in the change that fixes the issue to turn them on.
public sealed record KnownParityMismatch(int Issue, Func<ParityCase, bool> Covers);

public static class ParityKnownMismatches
{
    public const int StacMalformedLimitHasEmptyBody = 10972;

    public static readonly IReadOnlyList<KnownParityMismatch> All =
    [
        new(StacMalformedLimitHasEmptyBody, static parityCase =>
            parityCase.Surface == "stac" && parityCase.Query == ParityQuery.InvalidLimit),
    ];

    public static int? IssueFor(ParityCase parityCase)
        => All.FirstOrDefault(mismatch => mismatch.Covers(parityCase))?.Issue;
}

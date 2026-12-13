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
    public static readonly IReadOnlyList<KnownParityMismatch> All = [];

    public static int? IssueFor(ParityCase parityCase)
        => All.FirstOrDefault(mismatch => mismatch.Covers(parityCase))?.Issue;
}

// A read protocol that does not yet read back a feature written to an editable copy, and the open issue
// that covers it. The write-parity suite skips that reader; delete the entry in the change that fixes the issue.
public sealed record KnownReadBackGap(int Issue, string Reader);

public static class ParityKnownReadBackGaps
{
    public static readonly IReadOnlyList<KnownReadBackGap> All =
    [
        new(11116, "wfs-csv"),
        new(11116, "export-csv"),
    ];

    public static KnownReadBackGap? For(string reader) => All.FirstOrDefault(gap => gap.Reader == reader);
}

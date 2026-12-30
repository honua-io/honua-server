// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Geometries;
using Honua.Db.Postgres.Features.FileImport;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

internal sealed record WkbTallyOutcome
{
    public byte[]? Wkb { get; init; }
    public bool Skipped { get; init; }
    public bool SplitAtAntimeridian { get; init; }
    public int RepairedCount { get; init; }
    public int FittedToWebMercatorCount { get; init; }
    public int SplitCount { get; init; }
    public string[] Warnings { get; init; } = [];
}

internal static class ImportedGeometry
{
    public static (byte[]? Wkb, bool Skipped) CreateWkb(
        StreamingFileImportService service,
        IFeature feature,
        int targetSrid)
    {
        var outcome = CreateWkbWithTally(service, feature, targetSrid);
        return (outcome.Wkb, outcome.Skipped);
    }

    public static WkbTallyOutcome CreateWkbWithTally(
        StreamingFileImportService service,
        IFeature feature,
        int targetSrid)
    {
        var tallyType = typeof(StreamingFileImportService).GetNestedType(
            "GeometryRepairTally",
            BindingFlags.NonPublic)!;
        var tally = Activator.CreateInstance(tallyType, nonPublic: true)!;
        var contextType = typeof(StreamingFileImportService).GetNestedType(
            "WkbGateContext",
            BindingFlags.NonPublic)!;
        var context = Activator.CreateInstance(contextType)!;
        contextType.GetProperty("WkbWriter")!.SetValue(context, new GeometryWkbWriter());
        contextType.GetProperty("RepairTally")!.SetValue(context, tally);
        contextType.GetProperty("TargetSrid")!.SetValue(context, targetSrid);
        var method = typeof(StreamingFileImportService).GetMethod(
            "CreateWkb",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var raw = method.Invoke(service, [feature, context])!;
        var type = raw.GetType();
        var warnings = ((IEnumerable<string>)tallyType.GetMethod("Warnings")!.Invoke(tally, null)!).ToArray();
        return new WkbTallyOutcome
        {
            Wkb = (byte[]?)type.GetProperty("Wkb")!.GetValue(raw),
            Skipped = (bool)type.GetProperty("Skipped")!.GetValue(raw)!,
            SplitAtAntimeridian = (bool)type.GetProperty("SplitAtAntimeridian")!.GetValue(raw)!,
            RepairedCount = (int)tallyType.GetProperty("Repaired")!.GetValue(tally)!,
            FittedToWebMercatorCount = (int)tallyType.GetProperty("FittedToWebMercator")!.GetValue(tally)!,
            SplitCount = (int)tallyType.GetProperty("SplitAtAntimeridian")!.GetValue(tally)!,
            Warnings = warnings
        };
    }
}

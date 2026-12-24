// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Geometries;
using Honua.Db.Postgres.Features.FileImport;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

internal static class ImportedGeometry
{
    public static (byte[]? Wkb, bool Skipped) CreateWkb(
        StreamingFileImportService service,
        IFeature feature,
        int targetSrid)
    {
        var tallyType = typeof(StreamingFileImportService).GetNestedType(
            "GeometryRepairTally",
            BindingFlags.NonPublic);
        var tally = Activator.CreateInstance(tallyType!, nonPublic: true);
        var method = typeof(StreamingFileImportService).GetMethod(
            "CreateWkb",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var raw = method!.Invoke(service, [feature, new GeometryWkbWriter(), tally!, targetSrid]);
        var type = raw!.GetType();
        return (
            (byte[]?)type.GetProperty("Wkb")!.GetValue(raw),
            (bool)type.GetProperty("Skipped")!.GetValue(raw)!);
    }
}

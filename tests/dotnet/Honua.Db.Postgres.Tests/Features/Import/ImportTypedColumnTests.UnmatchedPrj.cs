// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ShapefileWithUnrecognisedPrj_NamesTheCoordinateSystem()
    {
        using var zip = new MemoryStream(CreateShapefileZip([new NetTopologySuite.Features.Feature(
            new NetTopologySuite.Geometries.Point(1, 2), new NetTopologySuite.Features.AttributesTable { { "name", "a" } })]));
        var bytes = ReplacePrj(zip, "LOCAL_CS[\"County Survey Grid\",LOCAL_DATUM[\"none\",0],UNIT[\"foot\",0.3048]]");

        var imported = await TryImportAsync(new ImportSource("local_cs", "survey.zip", bytes) { SourceSrid = null });

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorMessage.Should().Be(
            "The shapefile's .prj file describes the local (engineering) coordinate system 'County Survey Grid', which could not be "
            + "matched to an EPSG code. Supply the EPSG code of the data's coordinate system as sourceSrid.");
    }

    private static byte[] ReplacePrj(MemoryStream zip, string prj)
    {
        using var output = new MemoryStream();
        using (var source = new ZipArchive(zip, ZipArchiveMode.Read))
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                using var writer = target.CreateEntry(entry.FullName).Open();
                if (entry.FullName.EndsWith(".prj", StringComparison.OrdinalIgnoreCase))
                {
                    writer.Write(Encoding.ASCII.GetBytes(prj));
                    continue;
                }

                using var reader = entry.Open();
                reader.CopyTo(writer);
            }
        }

        return output.ToArray();
    }
}

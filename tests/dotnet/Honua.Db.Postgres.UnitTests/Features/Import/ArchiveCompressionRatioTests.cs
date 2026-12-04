// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

public sealed class ArchiveCompressionRatioTests
{
    [UnitTest]
    public async Task PreviewFileAsync_SparseWideTextDbf_IsNotRefusedAsAZipBomb()
    {
        var sparse = new ShapefileTestFiles
        {
            Fields = [.. Enumerable.Range(1, 10).Select(index => ($"TEXT{index}", 'C', 254, 0))]
        };
        for (var row = 0; row < 5000; row++)
        {
            sparse.Shapes.Add(ShapefileTestFiles.PointRecord(-157.8, 21.3));
            sparse.Rows.Add([$"Parcel{row}", .. Enumerable.Repeat(string.Empty, 9)]);
        }

        await using var zip = ShapefileTestFiles.Zip(sparse.Build());

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "parcels.zip");

        preview.TotalFeatureCount.Should().BePositive();
    }

    [UnitTest]
    public async Task PreviewFileAsync_ZeroFilledEntryBeyondTheRatioFloor_IsRefusedAsAZipBomb()
    {
        var files = ShapefileTestFiles.Points(1).Build();
        await using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (extension, bytes) in files.Where(file => file.Key != ".dbf"))
            {
                await using var entry = archive.CreateEntry("data" + extension).Open();
                await entry.WriteAsync(bytes);
            }

            await using var bomb = archive.CreateEntry("data.dbf", CompressionLevel.SmallestSize).Open();
            var zeros = new byte[1024 * 1024];
            for (var written = 0; written < 300; written++)
            {
                await bomb.WriteAsync(zeros);
            }
        }

        zip.Position = 0;

        var preview = () => PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "bomb.zip");

        await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*compression ratio*");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Infrastructure;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ArchiveExtractionSafetyTests
{
    [Fact]
    public async Task PreviewFileAsync_KmzWithExcessiveCompressionRatio_ThrowsInvalidDataException()
    {
        var limits = new ImportLimits
        {
            MaxArchiveCompressionRatio = 10,
            MinArchiveRatioCheckedBytes = 0,
            MaxArchiveEntryBytes = 10 * 1024 * 1024,
            MaxArchiveExtractedBytes = 20 * 1024 * 1024
        };

        await using var stream = CreateZipArchive(
            ("doc.kml", Encoding.UTF8.GetBytes(new string('A', 2 * 1024 * 1024))));
        var service = CreateService(limits);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => service.PreviewFileAsync(stream, "malicious.kmz"));

        exception.Message.Should().Contain("compression ratio");
    }

    [Fact]
    public async Task PreviewFileAsync_ShapefileZipExceedingEntryLimit_ThrowsInvalidDataException()
    {
        var limits = new ImportLimits
        {
            MaxArchiveEntryBytes = 1024,
            MaxArchiveExtractedBytes = 10 * 1024,
            MaxArchiveCompressionRatio = 10_000
        };

        await using var stream = CreateZipArchive(
            ("layer.shp", CreatePatternBytes(2048)),
            ("layer.dbf", CreatePatternBytes(128)));
        var service = CreateService(limits);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => service.PreviewFileAsync(stream, "malicious.zip"));

        exception.Message.Should().Contain("maximum uncompressed size");
    }

    [Fact]
    public async Task PreviewFileAsync_ShapefileZipExceedingTotalExtractionLimit_ThrowsInvalidDataException()
    {
        var limits = new ImportLimits
        {
            MaxArchiveEntryBytes = 2000,
            MaxArchiveExtractedBytes = 2500,
            MaxArchiveCompressionRatio = 10_000
        };

        await using var stream = CreateZipArchive(
            ("layer.shp", CreatePatternBytes(1600)),
            ("layer.dbf", CreatePatternBytes(1600)));
        var service = CreateService(limits);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => service.PreviewFileAsync(stream, "malicious.zip"));

        exception.Message.Should().Contain("maximum total uncompressed size");
    }

    [Fact]
    public async Task PreviewFileAsync_ShapefileZip_DoesNotPairComponentsAcrossDirectories()
    {
        await using var stream = CreateZipArchive(
            ("alpha/roads.shp", CreatePatternBytes(128)),
            ("beta/roads.dbf", CreatePatternBytes(128)));
        var service = CreateService();

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => service.PreviewFileAsync(stream, "mixed.zip"));

        exception.Message.Should().Contain("required .shp and .dbf");
    }

    [Theory]
    [InlineData("../escape.shp")]
    [InlineData("sub/../../escape.shp")]
    [InlineData("/etc/passwd")]
    [InlineData("")]
    [InlineData("   ")]
    public void CombineScratchComponentPath_TraversalOrRootedEntry_ThrowsInvalidDataException(string entryName)
    {
        var scratchDir = Path.Join(Path.GetTempPath(), $"honua-zipslip-{Guid.NewGuid():N}");

        var act = () => StreamingFileImportService.CombineScratchComponentPath(scratchDir, entryName);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void CombineScratchComponentPath_BackslashTraversalEntry_NeverEscapesScratchDir()
    {
        var scratchDir = Path.GetFullPath(Path.Join(Path.GetTempPath(), $"honua-zipslip-{Guid.NewGuid():N}"));
        var rootPrefix = scratchDir.EndsWith(Path.DirectorySeparatorChar)
            ? scratchDir
            : scratchDir + Path.DirectorySeparatorChar;

        if (OperatingSystem.IsWindows())
        {
            var act = () => StreamingFileImportService.CombineScratchComponentPath(scratchDir, @"sub\..\..\escape.shp");
            act.Should().Throw<InvalidDataException>();
            return;
        }

        // On Unix, backslash is a literal filename character, not a separator; the resolved path stays inside scratchDir.
        var resolved = StreamingFileImportService.CombineScratchComponentPath(scratchDir, @"sub\..\..\escape.shp");
        resolved.Should().StartWith(rootPrefix);
    }

    [Fact]
    public void CombineScratchComponentPath_ValidNestedEntry_StaysInsideScratchDir()
    {
        var scratchDir = Path.GetFullPath(Path.Join(Path.GetTempPath(), $"honua-zipslip-{Guid.NewGuid():N}"));
        var resolved = StreamingFileImportService.CombineScratchComponentPath(scratchDir, "nested/layer.shp");
        resolved.Should().Be(Path.Join(scratchDir, "nested", "layer.shp"));
    }

    private static IFileImportService CreateService(ImportLimits limits) =>
        PreviewImportServiceFactory.Create(limits);

    private static IFileImportService CreateService() =>
        PreviewImportServiceFactory.Create();

    private static MemoryStream CreateZipArchive(params (string Name, byte[] Content)[] entries)
    {
        var stream = new MemoryStream();

        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.SmallestSize);
                using var entryStream = entry.Open();
                entryStream.Write(content, 0, content.Length);
            }
        }

        stream.Position = 0;
        return stream;
    }

    private static byte[] CreatePatternBytes(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }

        return bytes;
    }

}

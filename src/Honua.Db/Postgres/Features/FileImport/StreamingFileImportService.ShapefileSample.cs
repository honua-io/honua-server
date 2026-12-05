// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private const int DbfRecordCountOffset = 4;

    private sealed record ShapefileSampleTarget
    {
        public required ShapefileArchiveDataset Entries { get; init; }
        public required string ScratchDirectory { get; init; }
        public required ArchiveExtractionBudget Budget { get; init; }
        public required int Records { get; init; }

        public FileStream Create(string extension)
            => File.Create(CombineScratchComponentPath(ScratchDirectory, Entries.BaseName + extension));
    }

    private sealed record EntryPrefixCopy
    {
        public required Stream Source { get; init; }
        public required Stream Destination { get; init; }
        public required long ByteCount { get; init; }
        public required string EntryName { get; init; }
    }

    // A preview reads only its sample. When the .dbf declares more records than the sample, the .shp, .shx and
    // .dbf are extracted as their first records with headers rewritten to match, so the structure checks and the
    // reader see a complete small shapefile and the rest of a large archive is never inflated. The headers of the
    // whole .shp and .dbf are still checked against their sizes, and every entry's declared size against the
    // archive limits, before anything is inflated; damage inside records past the sample is reported by the
    // import. Returns false, extracting nothing, when the whole shapefile fits the sample.
    private static async Task<bool> TryExtractShapefileSampleAsync(ShapefileSampleTarget target, CancellationToken cancellationToken)
    {
        EnsureSampleEntriesFitBudget(target);
        if (!await TryExtractDbfSampleAsync(target, cancellationToken))
        {
            return false;
        }

        await ExtractShpSampleAsync(target, cancellationToken);
        await ExtractShxSampleAsync(target, cancellationToken);
        return true;
    }

    private static void EnsureSampleEntriesFitBudget(ShapefileSampleTarget target)
    {
        var entries = target.Entries;
        var declaredBytes = target.Budget.TotalExtractedBytes;
        foreach (var entry in new[] { entries.ShpEntry, entries.DbfEntry, entries.ShxEntry }.OfType<ZipArchiveEntry>())
        {
            EnsureEntryFitsBudget(entry, target.Budget, declaredBytes);
            declaredBytes += entry.Length;
        }
    }

    private static async Task<bool> TryExtractDbfSampleAsync(ShapefileSampleTarget target, CancellationToken cancellationToken)
    {
        var entry = target.Entries.DbfEntry;
        await using var dbf = entry.Open();
        var fixedHeader = await ReadHeaderBytesAsync(dbf, DbfStructure.FileHeaderLength, cancellationToken);
        var header = DbfStructure.ParseHeader(fixedHeader, entry.Length);
        if (header.RecordCount <= target.Records)
        {
            return false;
        }

        DbfStructure.EnsureDeclaredRecordsPresent(header, entry.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(fixedHeader.AsSpan(DbfRecordCountOffset), (uint)target.Records);
        await using var sample = target.Create(".dbf");
        await sample.WriteAsync(fixedHeader, cancellationToken);
        var sampleBytes = header.HeaderLength - DbfStructure.FileHeaderLength + ((long)target.Records * header.RecordLength);
        await CopyEntryPrefixAsync(new EntryPrefixCopy { Source = dbf, Destination = sample, ByteCount = sampleBytes, EntryName = entry.FullName }, target.Budget, cancellationToken);
        return true;
    }

    private static async Task ExtractShpSampleAsync(ShapefileSampleTarget target, CancellationToken cancellationToken)
    {
        var entry = target.Entries.ShpEntry;
        await using var shp = entry.Open();
        await using var sample = target.Create(".shp");
        var mainHeader = await ReadHeaderBytesAsync(shp, ShapefileStructure.MainHeaderLength, cancellationToken);
        await sample.WriteAsync(mainHeader, cancellationToken);
        if (mainHeader.Length < ShapefileStructure.MainHeaderLength)
        {
            return;
        }

        ShapefileStructure.EnsureDeclaredLength(mainHeader, entry.Length);
        var recordHeader = new byte[ShapefileStructure.RecordHeaderLength];
        for (var record = 0; record < target.Records; record++)
        {
            var read = await shp.ReadAtLeastAsync(recordHeader, recordHeader.Length, throwOnEndOfStream: false, cancellationToken);
            await sample.WriteAsync(recordHeader.AsMemory(0, read), cancellationToken);
            if (read < recordHeader.Length)
            {
                break;
            }

            var contentBytes = 2L * BinaryPrimitives.ReadInt32BigEndian(recordHeader.AsSpan(4));
            await CopyEntryPrefixAsync(new EntryPrefixCopy { Source = shp, Destination = sample, ByteCount = contentBytes, EntryName = entry.FullName }, target.Budget, cancellationToken);
        }

        await RewriteMainHeaderLengthAsync(sample, mainHeader, cancellationToken);
    }

    private static async Task ExtractShxSampleAsync(ShapefileSampleTarget target, CancellationToken cancellationToken)
    {
        if (target.Entries.ShxEntry is not { } entry)
        {
            return;
        }

        await using var shx = entry.Open();
        await using var sample = target.Create(".shx");
        var mainHeader = await ReadHeaderBytesAsync(shx, ShapefileStructure.MainHeaderLength, cancellationToken);
        await sample.WriteAsync(mainHeader, cancellationToken);
        var indexBytes = (long)target.Records * ShapefileStructure.IndexEntryLength;
        await CopyEntryPrefixAsync(new EntryPrefixCopy { Source = shx, Destination = sample, ByteCount = indexBytes, EntryName = entry.FullName }, target.Budget, cancellationToken);
        await RewriteMainHeaderLengthAsync(sample, mainHeader, cancellationToken);
    }

    private static async Task<byte[]> ReadHeaderBytesAsync(Stream source, int length, CancellationToken cancellationToken)
    {
        var header = new byte[length];
        var read = await source.ReadAtLeastAsync(header, length, throwOnEndOfStream: false, cancellationToken);
        return read == length ? header : header[..read];
    }

    private static async Task RewriteMainHeaderLengthAsync(FileStream sample, byte[] mainHeader, CancellationToken cancellationToken)
    {
        if (mainHeader.Length < ShapefileStructure.MainHeaderLength)
        {
            return;
        }

        BinaryPrimitives.WriteInt32BigEndian(mainHeader.AsSpan(ShapefileStructure.FileLengthOffset), checked((int)(sample.Length / 2)));
        sample.Position = 0;
        await sample.WriteAsync(mainHeader, cancellationToken);
    }

    private static async Task CopyEntryPrefixAsync(EntryPrefixCopy copy, ArchiveExtractionBudget budget, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var remaining = copy.ByteCount;
        while (remaining > 0)
        {
            var read = await copy.Source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read <= 0)
            {
                return;
            }

            EnsurePrefixChunkFitsBudget(copy, budget, read);
            await copy.Destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            budget.TotalExtractedBytes += read;
            remaining -= read;
        }
    }

    private static void EnsurePrefixChunkFitsBudget(EntryPrefixCopy copy, ArchiveExtractionBudget budget, int chunkBytes)
    {
        if (copy.Destination.Length + chunkBytes > budget.MaxEntryBytes)
        {
            throw new InvalidDataException(
                $"Archive entry '{copy.EntryName}' exceeds maximum uncompressed size ({budget.MaxEntryBytes:N0} bytes).");
        }

        if (chunkBytes > budget.MaxTotalBytes - budget.TotalExtractedBytes)
        {
            throw new InvalidDataException(
                $"Archive extraction exceeds maximum total uncompressed size ({budget.MaxTotalBytes:N0} bytes).");
        }
    }
}

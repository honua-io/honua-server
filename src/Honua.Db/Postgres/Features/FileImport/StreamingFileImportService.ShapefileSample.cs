// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private const int DbfRecordCountOffset = 4;

    // A preview reads only its sample. When the .dbf declares more records than the sample, the .shp, .shx and
    // .dbf are extracted as their first records with headers rewritten to match, so the structure checks and the
    // reader see a complete small shapefile and the rest of a large archive is never inflated. The headers of the
    // whole .shp and .dbf are still checked against their sizes, and every entry's declared size against the
    // archive limits, before anything is inflated; damage inside records past the sample is
    // reported by the import. Returns false, extracting nothing, when the whole shapefile fits the sample.
    private static async Task<bool> TryExtractShapefileSampleAsync(
        ShapefileArchiveDataset entries,
        string scratchDir,
        ArchiveExtractionBudget budget,
        int sampleRecords,
        CancellationToken cancellationToken)
    {
        var declaredBytes = budget.TotalExtractedBytes;
        foreach (var entry in new[] { entries.ShpEntry, entries.DbfEntry, entries.ShxEntry }.OfType<ZipArchiveEntry>())
        {
            EnsureEntryFitsBudget(entry, budget, declaredBytes);
            declaredBytes += entry.Length;
        }

        await using var dbf = entries.DbfEntry.Open();
        var dbfFixedHeader = await ReadHeaderBytesAsync(dbf, DbfStructure.FileHeaderLength, cancellationToken);
        var dbfHeader = DbfStructure.ParseHeader(dbfFixedHeader, entries.DbfEntry.Length);
        if (dbfHeader.RecordCount <= sampleRecords)
        {
            return false;
        }

        DbfStructure.EnsureDeclaredRecordsPresent(dbfHeader, entries.DbfEntry.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(dbfFixedHeader.AsSpan(DbfRecordCountOffset), (uint)sampleRecords);
        await using (var dbfSample = File.Create(CombineScratchComponentPath(scratchDir, entries.BaseName + ".dbf")))
        {
            await dbfSample.WriteAsync(dbfFixedHeader, cancellationToken);
            var dbfSampleBytes = dbfHeader.HeaderLength - DbfStructure.FileHeaderLength + ((long)sampleRecords * dbfHeader.RecordLength);
            await CopyEntryPrefixAsync(dbf, dbfSample, dbfSampleBytes, budget, entries.DbfEntry.FullName, cancellationToken);
        }

        await ExtractShpSampleAsync(entries, scratchDir, budget, sampleRecords, cancellationToken);
        if (entries.ShxEntry is { } shxEntry)
        {
            await using var shx = shxEntry.Open();
            await using var shxSample = File.Create(CombineScratchComponentPath(scratchDir, entries.BaseName + ".shx"));
            var shxHeader = await ReadHeaderBytesAsync(shx, ShapefileStructure.MainHeaderLength, cancellationToken);
            await shxSample.WriteAsync(shxHeader, cancellationToken);
            await CopyEntryPrefixAsync(shx, shxSample, (long)sampleRecords * ShapefileStructure.IndexEntryLength, budget, shxEntry.FullName, cancellationToken);
            await RewriteMainHeaderLengthAsync(shxSample, shxHeader, cancellationToken);
        }

        return true;
    }

    private static async Task ExtractShpSampleAsync(
        ShapefileArchiveDataset entries,
        string scratchDir,
        ArchiveExtractionBudget budget,
        int sampleRecords,
        CancellationToken cancellationToken)
    {
        await using var shp = entries.ShpEntry.Open();
        await using var shpSample = File.Create(CombineScratchComponentPath(scratchDir, entries.BaseName + ".shp"));
        var mainHeader = await ReadHeaderBytesAsync(shp, ShapefileStructure.MainHeaderLength, cancellationToken);
        await shpSample.WriteAsync(mainHeader, cancellationToken);
        if (mainHeader.Length < ShapefileStructure.MainHeaderLength)
        {
            return;
        }

        ShapefileStructure.EnsureDeclaredLength(mainHeader, entries.ShpEntry.Length);
        var recordHeader = new byte[ShapefileStructure.RecordHeaderLength];
        for (var record = 0; record < sampleRecords; record++)
        {
            var read = await shp.ReadAtLeastAsync(recordHeader, recordHeader.Length, throwOnEndOfStream: false, cancellationToken);
            await shpSample.WriteAsync(recordHeader.AsMemory(0, read), cancellationToken);
            if (read < recordHeader.Length)
            {
                break;
            }

            var contentBytes = 2L * BinaryPrimitives.ReadInt32BigEndian(recordHeader.AsSpan(4));
            await CopyEntryPrefixAsync(shp, shpSample, contentBytes, budget, entries.ShpEntry.FullName, cancellationToken);
        }

        await RewriteMainHeaderLengthAsync(shpSample, mainHeader, cancellationToken);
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

    private static async Task CopyEntryPrefixAsync(
        Stream source,
        Stream destination,
        long byteCount,
        ArchiveExtractionBudget budget,
        string entryName,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var remaining = byteCount;
        while (remaining > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read <= 0)
            {
                return;
            }

            if (destination.Length + read > budget.MaxEntryBytes)
            {
                throw new InvalidDataException(
                    $"Archive entry '{entryName}' exceeds maximum uncompressed size ({budget.MaxEntryBytes:N0} bytes).");
            }

            if (read > budget.MaxTotalBytes - budget.TotalExtractedBytes)
            {
                throw new InvalidDataException(
                    $"Archive extraction exceeds maximum total uncompressed size ({budget.MaxTotalBytes:N0} bytes).");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            budget.TotalExtractedBytes += read;
            remaining -= read;
        }
    }
}

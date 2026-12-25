// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.IO.Compression;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    // Each import gets its own uniquely named directory directly under the configured temp path,
    // created owner-only on Unix, so other OS users and processes can neither block nor read it.
    private static string CreatePrivateScratchDirectory(string prefix)
        => Directory.CreateTempSubdirectory(prefix).FullName;

    private static bool IsZipFileName(string fileName)
        => string.Equals(Path.GetExtension(fileName), ".zip", StringComparison.OrdinalIgnoreCase);

    private static bool IsKmzFileName(string fileName)
        => string.Equals(Path.GetExtension(fileName), ".kmz", StringComparison.OrdinalIgnoreCase);

    private async Task<ShapefileScratch> PrepareShapefileScratchAsync(
        ShapefileArchiveSource source,
        CancellationToken cancellationToken)
    {
        var stream = source.Stream;
        if (!IsZipFileName(source.FileName))
        {
            throw new NotSupportedException("Shapefile imports require a .zip containing .shp and .dbf files.");
        }

        var scratchDir = CreatePrivateScratchDirectory("honua-shapefile-");

        string? zipPath = null;
        Stream? zipStream = null;
        var leaveOpen = false;
        var succeeded = false;

        try
        {
            if (stream.CanSeek)
            {
                if (stream.Position != 0)
                {
                    stream.Position = 0;
                }

                zipStream = stream;
                leaveOpen = true;
            }
            else
            {
                zipPath = Path.Join(scratchDir, "upload.zip");
                await using (var zipFileStream = File.Create(zipPath))
                {
                    await stream.CopyToAsync(zipFileStream, cancellationToken);
                }

                zipStream = File.OpenRead(zipPath);
            }

            using var archive = OpenUploadedZip(zipStream, _limits.MaxArchiveEntries);
            var entries = ShapefileArchiveDatasets.Select(archive, source.SourceLayer);
            var extractionBudget = CreateArchiveExtractionBudget();

            var shpPath = CombineScratchComponentPath(scratchDir, entries.BaseName + ".shp");
            var dbfPath = CombineScratchComponentPath(scratchDir, entries.BaseName + ".dbf");

            var sampled = source.SampleRecords is { } sampleRecords
                && await TryExtractShapefileSampleAsync(
                    new ShapefileSampleTarget { Entries = entries, ScratchDirectory = scratchDir, Budget = extractionBudget, Records = sampleRecords }, cancellationToken);
            if (!sampled)
            {
                await ExtractEntryAsync(new ArchiveEntryExtraction(entries.ShpEntry, shpPath), extractionBudget, cancellationToken);
                await ExtractEntryAsync(new ArchiveEntryExtraction(entries.DbfEntry, dbfPath), extractionBudget, cancellationToken);
                if (entries.ShxEntry != null)
                {
                    await ExtractEntryAsync(new ArchiveEntryExtraction(entries.ShxEntry, CombineScratchComponentPath(scratchDir, entries.BaseName + ".shx")), extractionBudget, cancellationToken);
                }
            }

            if (entries.PrjEntry != null)
            {
                await ExtractEntryAsync(new ArchiveEntryExtraction(entries.PrjEntry, CombineScratchComponentPath(scratchDir, entries.BaseName + ".prj")), CreateSidecarExtractionBudget(), cancellationToken);
            }

            if (entries.CpgEntry != null)
            {
                await ExtractEntryAsync(new ArchiveEntryExtraction(entries.CpgEntry, CombineScratchComponentPath(scratchDir, entries.BaseName + ".cpg")), CreateSidecarExtractionBudget(), cancellationToken);
            }

            succeeded = true;
            return new ShapefileScratch(scratchDir, shpPath)
            {
                TextEncoding = await ShapefileTextEncoding.ResolveAsync(shpPath, cancellationToken)
            };
        }
        finally
        {
            if (zipStream != null && !leaveOpen)
            {
                await zipStream.DisposeAsync();
            }

            if (!succeeded)
            {
                CleanupShapefileScratchDirectory(scratchDir);
            }
            else if (!string.IsNullOrWhiteSpace(zipPath) && File.Exists(zipPath))
            {
                try
                {
                    File.Delete(zipPath);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Intentionally generic: best-effort temp-zip cleanup; log and continue rather
                    // than failing the import over a leftover temp file (the scratch directory
                    // cleanup on failure paths still runs).
                    ShapefileLog.DeleteZipFailed(_logger, ex, zipPath);
                }
            }
        }
    }

    private async Task<GeoPackageScratch> PrepareGeoPackageScratchAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var scratchDir = CreatePrivateScratchDirectory("honua-geopackage-");

        var filePath = Path.Join(scratchDir, "upload.gpkg");

        try
        {
            if (stream.CanSeek && stream.Position != 0)
            {
                stream.Position = 0;
            }

            await using var outputStream = new FileStream(filePath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = _limits.StreamBufferSize,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            });
            await stream.CopyToAsync(outputStream, cancellationToken);
            if (outputStream.Length == 0)
            {
                throw new InvalidDataException(EmptyUploadMessage);
            }

            return new GeoPackageScratch(scratchDir, filePath);
        }
        catch
        {
            CleanupGeoPackageScratchDirectory(scratchDir);
            throw;
        }
    }

    private async Task<KmzScratch> PrepareKmzScratchAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var scratchDir = CreatePrivateScratchDirectory("honua-kmz-");

        string? zipPath = null;
        Stream? zipStream = null;
        var leaveOpen = false;
        var succeeded = false;

        try
        {
            if (stream.CanSeek)
            {
                if (stream.Position != 0)
                {
                    stream.Position = 0;
                }

                zipStream = stream;
                leaveOpen = true;
            }
            else
            {
                zipPath = Path.Join(scratchDir, "upload.kmz");
                await using (var zipFileStream = File.Create(zipPath))
                {
                    await stream.CopyToAsync(zipFileStream, cancellationToken);
                }

                zipStream = File.OpenRead(zipPath);
            }

            using var archive = OpenUploadedZip(zipStream, _limits.MaxArchiveEntries);
            var kmlEntry = SelectKmzKmlEntry(archive)
                ?? throw new InvalidDataException("KMZ does not contain a .kml file.");
            var extractionBudget = CreateArchiveExtractionBudget();

            var kmlPath = Path.Join(scratchDir, "doc.kml");
            await ExtractEntryAsync(new ArchiveEntryExtraction(kmlEntry, kmlPath), extractionBudget, cancellationToken);

            succeeded = true;
            return new KmzScratch(scratchDir, kmlPath);
        }
        finally
        {
            if (zipStream != null && !leaveOpen)
            {
                await zipStream.DisposeAsync();
            }

            if (!succeeded)
            {
                CleanupKmzScratchDirectory(scratchDir);
            }
            else if (!string.IsNullOrWhiteSpace(zipPath) && File.Exists(zipPath))
            {
                try
                {
                    File.Delete(zipPath);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Intentionally generic: best-effort temp-zip cleanup; log and continue rather
                    // than failing the import over a leftover temp file (the scratch directory
                    // cleanup on failure paths still runs).
                    KmzLog.DeleteZipFailed(_logger, ex, zipPath);
                }
            }
        }
    }

    private async Task<GeoParquetScratch> PrepareGeoParquetScratchAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        if (stream.CanSeek)
        {
            if (stream.Position != 0)
            {
                stream.Position = 0;
            }

            return new GeoParquetScratch(stream, null);
        }

        var scratchDir = CreatePrivateScratchDirectory("honua-geoparquet-");

        var filePath = Path.Join(scratchDir, "upload.parquet");

        try
        {
            await using (var outputStream = new FileStream(filePath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = _limits.StreamBufferSize,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            }))
            {
                await stream.CopyToAsync(outputStream, cancellationToken);
            }

            var readStream = new FileStream(filePath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = _limits.StreamBufferSize,
                Options = FileOptions.Asynchronous | FileOptions.RandomAccess
            });

            return new GeoParquetScratch(readStream, scratchDir);
        }
        catch
        {
            CleanupGeoParquetScratchDirectory(scratchDir);
            throw;
        }
    }

    private async Task<FileGdbScratch> PrepareFileGdbScratchAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var scratchDir = CreatePrivateScratchDirectory("honua-filegdb-");

        string? zipPath = null;
        Stream? zipStream = null;
        var leaveOpen = false;
        var succeeded = false;

        try
        {
            if (stream.CanSeek)
            {
                if (stream.Position != 0)
                {
                    stream.Position = 0;
                }

                zipStream = stream;
                leaveOpen = true;
            }
            else
            {
                zipPath = Path.Join(scratchDir, "upload.gdb.zip");
                await using (var zipFileStream = File.Create(zipPath))
                {
                    await stream.CopyToAsync(zipFileStream, cancellationToken);
                }

                zipStream = File.OpenRead(zipPath);
            }

            using var archive = OpenUploadedZip(zipStream, _limits.MaxArchiveEntries);
            var extractionBudget = CreateArchiveExtractionBudget();
            var folders = new ArchiveFolderLimits();

            // Extract all entries, maintaining directory structure
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrEmpty(entry.Name) || OperatingSystemArchiveEntries.IsOperatingSystemMetadata(entry))
                {
                    continue;
                }

                // Security: prevent path traversal with multiple layers of protection
                if (string.IsNullOrEmpty(entry.FullName) || entry.FullName.Contains("..") ||
                    entry.FullName.StartsWith('/') || entry.FullName.StartsWith('\\'))
                {
                    throw new InvalidDataException("Archive contains invalid entry name.");
                }

                var entryPath = CombineScratchComponentPath(scratchDir, entry.FullName);

                folders.Add(Path.GetRelativePath(scratchDir, Path.GetDirectoryName(entryPath)!));
                Directory.CreateDirectory(Path.GetDirectoryName(entryPath)!);
                await ExtractEntryAsync(new ArchiveEntryExtraction(entry, entryPath), extractionBudget, cancellationToken);
            }

            // Find the .gdb directory
            var gdbDir = Directory.GetDirectories(scratchDir, "*.gdb", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (gdbDir == null)
            {
                // Maybe the files are at the root level (no subfolder)
                gdbDir = Directory.GetFiles(scratchDir, "a00000001.gdbtable", SearchOption.AllDirectories)
                    .Select(f => Path.GetDirectoryName(f))
                    .FirstOrDefault();
            }

            if (gdbDir == null)
            {
                throw new InvalidDataException("Archive does not contain a valid File Geodatabase (.gdb directory).");
            }

            succeeded = true;
            return new FileGdbScratch(scratchDir, gdbDir);
        }
        finally
        {
            if (zipStream != null && !leaveOpen)
            {
                await zipStream.DisposeAsync();
            }

            if (!succeeded)
            {
                CleanupFileGdbScratchDirectory(scratchDir);
            }
            else if (!string.IsNullOrWhiteSpace(zipPath) && File.Exists(zipPath))
            {
                try
                {
                    File.Delete(zipPath);
                }
                catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
                {
                    // Intentionally generic: best-effort temp-zip cleanup; the scratch directory
                    // deletion above already handles removal of this file regardless.
                }
            }
        }
    }

    // Callers own the stream and dispose it themselves, so the archive never closes it.
    private static ZipArchive OpenUploadedZip(Stream zipStream, int maxEntries)
    {
        if (zipStream.Length == 0)
        {
            throw new InvalidDataException(EmptyUploadMessage);
        }

        ZipDirectoryLimits.Ensure(zipStream, maxEntries);
        ZipArchive? archive = null;
        try
        {
            archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            // The central directory is only fully read when the entries are first listed.
            _ = archive.Entries.Count;
        }
        catch (InvalidDataException ex)
        {
            archive?.Dispose();
            throw new InvalidDataException(
                "The file is not a valid zip archive, or it is incomplete. Create the zip again and upload it again.", ex);
        }

        EnsureArchiveEntryCount(archive, maxEntries);
        return archive;
    }

    // The definition of one coordinate system, or the name of one text encoding; both are normally below 10 KB.
    private const long MaxShapefileSidecarBytes = 64 * 1024;

    private const string EmptyUploadMessage = "The uploaded file is empty.";

    private static ZipArchiveEntry? SelectKmzKmlEntry(ZipArchive archive)
    {
        ZipArchiveEntry? firstMatch = null;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || OperatingSystemArchiveEntries.IsOperatingSystemMetadata(entry))
            {
                continue;
            }

            if (!string.Equals(Path.GetExtension(entry.Name), ".kml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(entry.Name, "doc.kml", StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }

            firstMatch ??= entry;
        }

        return firstMatch;
    }

    internal static void EnsureArchiveEntryCount(ZipArchive archive, int maxEntries)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);

        if (archive.Entries.Count > maxEntries)
        {
            throw new InvalidDataException(
                $"Archive contains {archive.Entries.Count} entries, which exceeds the maximum of {maxEntries}.");
        }
    }

    private ArchiveExtractionBudget CreateSidecarExtractionBudget()
        => new(MaxShapefileSidecarBytes, MaxShapefileSidecarBytes, _limits.MaxArchiveCompressionRatio)
        {
            RatioCheckedEntryBytes = MaxShapefileSidecarBytes
        };

    private ArchiveExtractionBudget CreateArchiveExtractionBudget()
    {
        var maxEntryBytes = _limits.MaxArchiveEntryBytes > 0
            ? _limits.MaxArchiveEntryBytes
            : DefaultMaxArchiveEntryBytes;
        var maxTotalBytes = _limits.MaxArchiveExtractedBytes > 0
            ? _limits.MaxArchiveExtractedBytes
            : DefaultMaxArchiveExtractedBytes;
        var maxCompressionRatio = _limits.MaxArchiveCompressionRatio > 1
            ? _limits.MaxArchiveCompressionRatio
            : DefaultMaxArchiveCompressionRatio;

        if (maxTotalBytes < maxEntryBytes)
        {
            maxTotalBytes = maxEntryBytes;
        }

        return new ArchiveExtractionBudget(maxTotalBytes, maxEntryBytes, maxCompressionRatio)
        {
            RatioCheckedEntryBytes = Math.Max(0, _limits.MinArchiveRatioCheckedBytes)
        };
    }

    internal static string CombineScratchComponentPath(string scratchDir, string componentName)
    {
        if (string.IsNullOrWhiteSpace(componentName))
        {
            throw new InvalidDataException("Archive entry name cannot be empty.");
        }

        if (Path.IsPathRooted(componentName))
        {
            throw new InvalidDataException($"Archive entry name '{componentName}' resolves to an absolute path, which is not permitted.");
        }

        var fullScratchRoot = Path.GetFullPath(scratchDir);
        if (!fullScratchRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullScratchRoot += Path.DirectorySeparatorChar;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var fullPath = Path.GetFullPath(Path.Join(fullScratchRoot, componentName));
        if (!fullPath.StartsWith(fullScratchRoot, comparison))
        {
            throw new InvalidDataException($"Archive entry name '{componentName}' escapes the scratch directory.");
        }

        return fullPath;
    }

    // A geodatabase is one folder of files, usually at most a few levels deep in its archive.
    private sealed class ArchiveFolderLimits
    {
        private const int MaxDepth = 16;
        private const int MaxFolders = 1_000;

        private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

        public void Add(string relativeFolder)
        {
            if (relativeFolder.Count(static character => character == Path.DirectorySeparatorChar) >= MaxDepth)
            {
                throw new InvalidDataException($"The archive nests folders more than {MaxDepth} levels deep, the most an import accepts.");
            }

            _folders.Add(relativeFolder);
            if (_folders.Count > MaxFolders)
            {
                throw new InvalidDataException(string.Create(
                    CultureInfo.InvariantCulture, $"The archive holds files in more than {MaxFolders:N0} folders, the most an import accepts."));
            }
        }
    }

    private sealed record ArchiveEntryExtraction(ZipArchiveEntry Entry, string DestinationPath);

    private static async Task ExtractEntryAsync(
        ArchiveEntryExtraction extraction,
        ArchiveExtractionBudget extractionBudget,
        CancellationToken cancellationToken)
    {
        var entry = extraction.Entry;
        EnsureEntryFitsBudget(entry, extractionBudget, extractionBudget.TotalExtractedBytes);
        await using var entryStream = entry.Open();
        var request = new ScratchEntryCopyRequest
        {
            EntryStream = entryStream,
            EntryName = entry.FullName,
            CompressedLength = entry.CompressedLength,
            DestinationPath = extraction.DestinationPath,
            Budget = extractionBudget
        };
        await CopyEntryBoundedAsync(request, cancellationToken);
    }

    // Refuses an entry from its declared sizes before any of it is inflated. committedBytes counts the
    // extraction already charged to the archive, so the total ceiling applies to the whole set of entries.
    private static void EnsureEntryFitsBudget(ZipArchiveEntry entry, ArchiveExtractionBudget extractionBudget, long committedBytes)
    {
        if (entry.Length < 0 || entry.CompressedLength < 0)
        {
            throw new InvalidDataException($"Archive entry '{entry.FullName}' has an invalid size.");
        }

        if (entry.Length > extractionBudget.MaxEntryBytes)
        {
            throw new InvalidDataException(
                $"Archive entry '{entry.FullName}' exceeds maximum uncompressed size ({extractionBudget.MaxEntryBytes:N0} bytes).");
        }

        if (entry.Length > extractionBudget.MaxTotalBytes - committedBytes)
        {
            throw new InvalidDataException(
                $"Archive extraction exceeds maximum total uncompressed size ({extractionBudget.MaxTotalBytes:N0} bytes).");
        }

        if (entry.Length > 0)
        {
            if (entry.CompressedLength <= 0)
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' has invalid compressed size.");
            }

            if (extractionBudget.ExceedsCompressionRatio(entry.Length, entry.CompressedLength))
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' exceeds maximum compression ratio ({extractionBudget.MaxCompressionRatio:N0}).");
            }
        }
    }

    internal sealed class ScratchEntryCopyRequest
    {
        public required Stream EntryStream { get; init; }

        public required string EntryName { get; init; }

        public required long CompressedLength { get; init; }

        public required string DestinationPath { get; init; }

        public required ArchiveExtractionBudget Budget { get; init; }
    }

    internal static async Task CopyEntryBoundedAsync(
        ScratchEntryCopyRequest request,
        CancellationToken cancellationToken)
    {
        var entryExtractedBytes = 0L;
        var buffer = new byte[64 * 1024];
        await using var outputStream = File.Create(request.DestinationPath);
        while (true)
        {
            var bytesRead = await request.EntryStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (bytesRead <= 0)
            {
                break;
            }

            entryExtractedBytes += bytesRead;
            ValidateExtractedChunk(request, entryExtractedBytes, bytesRead);
            await outputStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
            request.Budget.TotalExtractedBytes += bytesRead;
        }
    }

    private static void ValidateExtractedChunk(
        ScratchEntryCopyRequest request,
        long entryExtractedBytes,
        int bytesRead)
    {
        var budget = request.Budget;
        if (request.CompressedLength <= 0)
        {
            throw new InvalidDataException($"Archive entry '{request.EntryName}' has invalid compressed size.");
        }

        if (budget.ExceedsCompressionRatio(entryExtractedBytes, request.CompressedLength))
        {
            throw new InvalidDataException(
                $"Archive entry '{request.EntryName}' exceeds maximum compression ratio ({budget.MaxCompressionRatio:N0}).");
        }

        if (entryExtractedBytes > budget.MaxEntryBytes)
        {
            throw new InvalidDataException(
                $"Archive entry '{request.EntryName}' exceeds maximum uncompressed size ({budget.MaxEntryBytes:N0} bytes).");
        }

        if (bytesRead > budget.MaxTotalBytes - budget.TotalExtractedBytes)
        {
            throw new InvalidDataException(
                $"Archive extraction exceeds maximum total uncompressed size ({budget.MaxTotalBytes:N0} bytes).");
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.IO.Compression;
using Honua.Core.Configuration;
using Honua.Core.Features.Import.Domain;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalVectorSourceReadJobExecutor
{
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlinkFileType = 0xA000;

    private readonly record struct ZipExtraction(string DatasetPath, string? Failure);

    private readonly record struct ZipExtractionLimits
    {
        public required long MaxEntry { get; init; }
        public required long MaxTotal { get; init; }
        public required double MaxRatio { get; init; }
        public required int MaxEntries { get; init; }
        public required long ArchiveBytes { get; init; }
    }

    private readonly record struct ZipExtractionTarget(
        string ExtractRoot,
        string FullExtractRoot,
        ZipExtractionLimits Limits);

    private sealed class DeclaredZipTotals
    {
        public long Uncompressed { get; set; }
        public long Compressed { get; set; }
    }

    private readonly record struct EntryWriteRequest
    {
        public required ZipArchiveEntry Entry { get; init; }
        public required string Destination { get; init; }
        public required byte[] Buffer { get; init; }
        public required ZipExtractionLimits Limits { get; init; }
        public required long WrittenTotal { get; init; }
    }

    private readonly record struct EntryCopyStreams(Stream Input, Stream Output);

    private readonly record struct EntryWriteResult(long WrittenTotal, string? Failure);

    private readonly record struct EntryDestinationResult(string Destination, string? Failure);

    internal readonly record struct ZipEntryRatioCheck
    {
        public required string EntryName { get; init; }
        public required long UncompressedBytes { get; init; }
        public required long CompressedBytes { get; init; }
        public required double MaxRatio { get; init; }
    }

    private static ZipExtractionLimits ResolveZipLimits(GdalWorkerOptions opts, long archiveBytes)
        => new()
        {
            MaxEntry = opts.MaxArchiveEntryBytes > 0 ? opts.MaxArchiveEntryBytes : FileSizeConstants.FiveHundredMB,
            MaxTotal = opts.MaxArchiveExtractedBytes > 0 ? opts.MaxArchiveExtractedBytes : FileSizeConstants.OneGB,
            MaxRatio = opts.MaxArchiveCompressionRatio > 1d ? opts.MaxArchiveCompressionRatio : 200d,
            MaxEntries = opts.MaxArchiveEntries > 0 ? opts.MaxArchiveEntries : 100_000,
            ArchiveBytes = archiveBytes,
        };

    private static async Task<ZipExtraction> ExtractZipSourceAsync(
        SourceStageRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var limits = ResolveZipLimits(request.Options, request.SourceBytes.LongLength);
        var extractRoot = Path.Join(request.Workspace, "src");
        var target = new ZipExtractionTarget(extractRoot, Path.GetFullPath(extractRoot) + Path.DirectorySeparatorChar, limits);

        using var stream = new MemoryStream(request.SourceBytes, writable: false);
        if (EnsureZipDirectory(stream, limits.MaxEntries) is { } directoryFailure)
        {
            return new ZipExtraction(string.Empty, directoryFailure);
        }

        if (await ExtractArchiveStreamAsync(stream, target, cancellationToken).ConfigureAwait(false) is { } extractFailure)
        {
            return new ZipExtraction(string.Empty, extractFailure);
        }

        var dataset = DiscoverDataset(extractRoot, request.SourceFormat);
        return new ZipExtraction(
            dataset,
            await RefuseUntrustedArchiveFilesAsync(dataset, extractRoot, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<string?> ExtractArchiveStreamAsync(
        Stream stream,
        ZipExtractionTarget target,
        CancellationToken cancellationToken)
    {
        ZipArchive? archive = null;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read);
            if (ValidateArchiveEntries(archive, target, cancellationToken) is { } validationFailure)
            {
                return validationFailure;
            }

            return await WriteArchiveEntriesAsync(archive, target, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return "Source ZIP archive is invalid or incomplete.";
        }
        finally
        {
            archive?.Dispose();
        }
    }

    private static string? EnsureZipDirectory(Stream stream, int maxEntries)
    {
        try
        {
            ZipDirectoryLimits.Ensure(stream, maxEntries);
            return null;
        }
        catch (InvalidDataException ex)
        {
            return ex.Message;
        }
    }

    private static string? ValidateArchiveEntries(
        ZipArchive archive,
        ZipExtractionTarget target,
        CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > target.Limits.MaxEntries)
        {
            return "Archive entry count " + archive.Entries.Count.ToString(CultureInfo.InvariantCulture)
                + " exceeds maximum " + target.Limits.MaxEntries.ToString(CultureInfo.InvariantCulture) + ".";
        }

        var totals = new DeclaredZipTotals();
        var paths = new GdalZipArchivePathTracker();
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ValidateDeclaredEntry(entry, target, totals) is { } failure)
            {
                return failure;
            }

            if (!paths.TryRegister(entry))
            {
                return GdalZipArchivePathTracker.ConflictingPathsMessage;
            }
        }

        return null;
    }

    private static async Task<string?> WriteArchiveEntriesAsync(
        ZipArchive archive,
        ZipExtractionTarget target,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(target.ExtractRoot);
        var buffer = new byte[64 * 1024];
        var writtenTotal = 0L;

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = new EntryWriteRequest
            {
                Entry = entry,
                Destination = string.Empty,
                Buffer = buffer,
                Limits = target.Limits,
                WrittenTotal = writtenTotal,
            };
            var entryWrite = await WriteSingleEntryAsync(request, target, cancellationToken).ConfigureAwait(false);
            if (entryWrite.Failure is not null)
            {
                return entryWrite.Failure;
            }

            writtenTotal = entryWrite.WrittenTotal;
        }

        return null;
    }

    private static async Task<EntryWriteResult> WriteSingleEntryAsync(
        EntryWriteRequest request,
        ZipExtractionTarget target,
        CancellationToken cancellationToken)
    {
        if (IsUnixSymlink(request.Entry))
        {
            return new EntryWriteResult(request.WrittenTotal, SymlinkEntryMessage(request.Entry.FullName));
        }

        var resolved = ResolveEntryDestination(request.Entry.FullName, target);
        if (resolved.Failure is not null)
        {
            return new EntryWriteResult(request.WrittenTotal, resolved.Failure);
        }

        if (IsDirectoryEntry(request.Entry))
        {
            try
            {
                Directory.CreateDirectory(resolved.Destination);
                return new EntryWriteResult(request.WrittenTotal, Failure: null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new EntryWriteResult(request.WrittenTotal, GdalZipArchivePathTracker.ConflictingPathsMessage);
            }
        }

        return await ExtractEntryFileAsync(request with { Destination = resolved.Destination }, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<EntryWriteResult> ExtractEntryFileAsync(
        EntryWriteRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var parent = Path.GetDirectoryName(request.Destination);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await using var entryStream = request.Entry.Open();
            await using var output = new FileStream(
                request.Destination, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            return await CopyEntryStreamAsync(new EntryCopyStreams(entryStream, output), request, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return new EntryWriteResult(request.WrittenTotal, "Archive entry could not be read.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new EntryWriteResult(request.WrittenTotal, GdalZipArchivePathTracker.ConflictingPathsMessage);
        }
    }

    private static async Task<EntryWriteResult> CopyEntryStreamAsync(
        EntryCopyStreams streams,
        EntryWriteRequest request,
        CancellationToken cancellationToken)
    {
        var entryWritten = 0L;
        var writtenTotal = request.WrittenTotal;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await streams.Input.ReadAsync(request.Buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return new EntryWriteResult(writtenTotal, Failure: null);
            }

            entryWritten += read;
            if (CheckExtractedBounds(request, entryWritten, writtenTotal + read) is { } failure)
            {
                return new EntryWriteResult(writtenTotal, failure);
            }

            await streams.Output.WriteAsync(request.Buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            writtenTotal += read;
        }
    }

    private static string? CheckExtractedBounds(
        EntryWriteRequest request,
        long entryWritten,
        long nextWrittenTotal)
    {
        if (entryWritten > request.Limits.MaxEntry)
        {
            return UncompressedSizeMessage(request.Entry.FullName, request.Limits.MaxEntry);
        }

        if (nextWrittenTotal > request.Limits.MaxTotal)
        {
            return TotalUncompressedMessage(request.Limits.MaxTotal);
        }

        return CheckCompressionRatio(request.Entry, entryWritten, request.Limits.MaxRatio);
    }

    private static string? ValidateDeclaredEntry(
        ZipArchiveEntry entry,
        ZipExtractionTarget target,
        DeclaredZipTotals totals)
    {
        if (IsUnixSymlink(entry))
        {
            return SymlinkEntryMessage(entry.FullName);
        }

        if (ResolveEntryDestination(entry.FullName, target) is { Failure: not null } invalidPath)
        {
            return invalidPath.Failure;
        }

        if (ValidateDeclaredSizes(entry, target.Limits, totals) is { } sizeFailure)
        {
            return sizeFailure;
        }

        return CheckCompressionRatio(entry, entry.Length, target.Limits.MaxRatio);
    }

    private static string? ValidateDeclaredSizes(
        ZipArchiveEntry entry,
        ZipExtractionLimits limits,
        DeclaredZipTotals totals)
    {
        if (entry.Length < 0 || entry.CompressedLength < 0 || entry.CompressedLength > limits.ArchiveBytes)
        {
            return "Archive entry '" + entry.FullName + "' has an invalid size.";
        }

        if (entry.CompressedLength > limits.ArchiveBytes - totals.Compressed)
        {
            return "Archive entry '" + entry.FullName + "' has an invalid compressed size.";
        }

        if (entry.Length > limits.MaxEntry)
        {
            return UncompressedSizeMessage(entry.FullName, limits.MaxEntry);
        }

        if (entry.Length > limits.MaxTotal - totals.Uncompressed)
        {
            return TotalUncompressedMessage(limits.MaxTotal);
        }

        totals.Uncompressed += entry.Length;
        totals.Compressed += entry.CompressedLength;
        return null;
    }

    internal static string? CheckCompressionRatio(ZipEntryRatioCheck check)
    {
        if (check.UncompressedBytes <= 0)
        {
            return null;
        }

        if (check.CompressedBytes <= 0)
        {
            return "Archive entry '" + check.EntryName + "' has invalid compressed size.";
        }

        return (double)check.UncompressedBytes / check.CompressedBytes > check.MaxRatio
            ? "Archive entry '" + check.EntryName + "' exceeds maximum compression ratio ("
                + check.MaxRatio.ToString(CultureInfo.InvariantCulture) + ")."
            : null;
    }

    private static string? CheckCompressionRatio(ZipArchiveEntry entry, long bytes, double maxRatio)
        => CheckCompressionRatio(new ZipEntryRatioCheck
        {
            EntryName = entry.FullName,
            UncompressedBytes = bytes,
            CompressedBytes = entry.CompressedLength,
            MaxRatio = maxRatio,
        });

    private static bool IsUnixSymlink(ZipArchiveEntry entry)
        => ((entry.ExternalAttributes >> 16) & UnixFileTypeMask) == UnixSymlinkFileType;

    private static string SymlinkEntryMessage(string fullName)
        => "Archive entry '" + fullName + "' is a symbolic link and is not permitted.";

    private static string UncompressedSizeMessage(string fullName, long maxEntry)
        => $"Archive entry '{fullName}' exceeds maximum uncompressed size ({maxEntry.ToString(CultureInfo.InvariantCulture)} bytes).";

    private static string TotalUncompressedMessage(long maxTotal)
        => $"Archive extraction exceeds maximum total uncompressed size ({maxTotal.ToString(CultureInfo.InvariantCulture)} bytes).";
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Core.Features.FileImport.Services;

internal static class CsvRecordSampler
{
    private const int DelimiterProbeRecordCount = 5;
    private const int MaxPrefetchedBytesMultiplier = DelimiterProbeRecordCount + 1;
    private const int MaxDelimiterProbePhysicalLines = 64;
    private static readonly char[] _candidateDelimiters = [',', '\t', ';', '|'];

    internal static async Task<BufferedTextLineReader> ReadSampleLinesAsync(
        BoundedTextLineReader lineReader,
        CancellationToken cancellationToken)
    {
        var maxRecordSizeBytes = GetMaxRecordSizeBytes(lineReader.MaxRecordBytes);
        var maxPrefetchedBytes = GetMaxPrefetchedBytes(lineReader.MaxRecordBytes);
        var sampleLines = new List<string>(DelimiterProbeRecordCount + 1);
        long prefetchedBytes = 0;
        var targetCount = DelimiterProbeRecordCount;

        while (sampleLines.Count < targetCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await ReadBoundedInnerLineAsync(lineReader, maxRecordSizeBytes, cancellationToken)
                .ConfigureAwait(false);
            if (line == null)
            {
                break;
            }

            // Leading padding is not a header. After the header, whitespace can
            // be a real value in an attribute-only row and must remain intact.
            if (sampleLines.Count == 0 && string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (sampleLines.Count == 0 && IsDeclaredDelimiterLine(line))
            {
                targetCount++;
            }

            var lineBytes = (long)Encoding.UTF8.GetByteCount(line);
            prefetchedBytes = AppendBoundedSampleLine(sampleLines, line, (prefetchedBytes + lineBytes, maxPrefetchedBytes));
        }

        return new BufferedTextLineReader(lineReader, sampleLines);
    }

    private static long AppendBoundedSampleLine(
        List<string> sampleLines,
        string line,
        (long NextBytes, long MaxBytes) budget)
    {
        if (budget.NextBytes > budget.MaxBytes)
        {
            throw CreatePrefetchSizeLimitException(budget.MaxBytes);
        }

        sampleLines.Add(line);
        return budget.NextBytes;
    }

    internal static async Task<List<string>> ReadBufferedRecordsAsync(
        BufferedTextLineReader reader,
        char delimiter,
        CancellationToken cancellationToken)
    {
        var records = new List<string>(DelimiterProbeRecordCount);
        while (records.Count < DelimiterProbeRecordCount)
        {
            var record = await ReadCsvRecordAsync(reader, delimiter, cancellationToken).ConfigureAwait(false);
            if (record == null)
            {
                break;
            }

            if (!string.IsNullOrEmpty(record))
            {
                records.Add(record);
            }
        }

        return records;
    }

    // Excel writes "sep=;" as the first line when the list separator is not a comma; it is not a header.
    internal static char? TakeDeclaredDelimiter(BufferedTextLineReader sampleReader)
    {
        if (sampleReader.PrefetchedCount == 0 || !IsDeclaredDelimiterLine(sampleReader.GetPrefetched(0)))
        {
            return null;
        }

        var first = sampleReader.GetPrefetched(0).TrimStart('\uFEFF').TrimEnd('\r', '\n');
        sampleReader.RemoveFirstPrefetched();
        return first[4];
    }

    internal static async Task<char> DetectDelimiterAsync(
        BufferedTextLineReader sampleReader,
        CancellationToken cancellationToken)
    {
        if (sampleReader.PrefetchedCount == 0)
        {
            return ',';
        }

        var bestDelimiter = ',';
        var bestScore = int.MinValue;

        foreach (var candidate in _candidateDelimiters)
        {
            var sample = await CollectCandidateRecordsAsync(
                sampleReader,
                candidate,
                cancellationToken).ConfigureAwait(false);
            if (sample.Records.Count == 0)
            {
                continue;
            }

            var score = ScoreCandidate(sample, candidate);
            if (score > bestScore)
            {
                bestDelimiter = candidate;
                bestScore = score;
            }
        }

        return bestDelimiter;
    }

    internal static async Task<string?> ReadCsvRecordAsync(
        BufferedTextLineReader lineReader,
        char delimiter,
        CancellationToken cancellationToken)
    {
        var maxRecordSizeBytes = GetMaxRecordSizeBytes(lineReader.MaxRecordBytes);
        var line = await ReadBoundedLineAsync(lineReader, maxRecordSizeBytes, cancellationToken)
            .ConfigureAwait(false);
        if (line == null)
        {
            return null;
        }

        // Quote state advances once per physical line. Rescanning the accumulated
        // record made one multi-line field quadratic in its length.
        var cursor = CsvQuoteCursor.Start.Advance(line, delimiter);
        if (!cursor.InQuotes)
        {
            return line;
        }

        var state = new QuotedRecordState
        {
            FirstLine = line,
            Cursor = cursor,
            Delimiter = delimiter,
            MaxRecordSizeBytes = maxRecordSizeBytes
        };
        return await CompleteQuotedRecordAsync(lineReader, state, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<string?> ReadBoundedInnerLineAsync(
        BoundedTextLineReader lineReader,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var (line, exceededLimit) = await lineReader.ReadLineAsync(maxBytes, cancellationToken)
            .ConfigureAwait(false);
        if (exceededLimit)
        {
            throw CreateRecordSizeLimitException(maxBytes);
        }

        return line;
    }

    private static async Task<string?> ReadBoundedLineAsync(
        BufferedTextLineReader lineReader,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var (line, exceededLimit) = await lineReader.ReadLineAsync(maxBytes, cancellationToken)
            .ConfigureAwait(false);
        if (exceededLimit)
        {
            throw CreateRecordSizeLimitException(maxBytes);
        }

        return line;
    }

    private static async Task<string> CompleteQuotedRecordAsync(
        BufferedTextLineReader lineReader,
        QuotedRecordState state,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder(state.FirstLine);
        long currentSize = Encoding.UTF8.GetByteCount(state.FirstLine);
        var cursor = state.Cursor;

        while (cursor.InQuotes)
        {
            var remainingBytes = state.MaxRecordSizeBytes - currentSize - 1;
            var (nextLine, exceededLimit) = await lineReader.ReadLineAsync(remainingBytes, cancellationToken)
                .ConfigureAwait(false);
            if (exceededLimit)
            {
                throw CreateRecordSizeLimitException(state.MaxRecordSizeBytes);
            }
            if (nextLine == null)
            {
                // EOF reached with an open quote — the CSV is malformed and any
                // downstream parse would yield a silently truncated record.
                throw new InvalidDataException(
                    "CSV file ended while still inside a quoted field. "
                    + "The last record contains an unbalanced double-quote.");
            }

            builder.Append('\n');
            builder.Append(nextLine);
            currentSize += Encoding.UTF8.GetByteCount(nextLine) + 1;
            cursor = cursor.Advance(nextLine, state.Delimiter);
        }

        return builder.ToString();
    }

    private static bool IsDeclaredDelimiterLine(string line)
        => line.TrimStart('\uFEFF').TrimEnd('\r', '\n') is { Length: 5 } first
            && first.StartsWith("sep=", StringComparison.OrdinalIgnoreCase);

    internal static long GetMaxRecordSizeBytes(long configuredMaxBytes)
        => configuredMaxBytes > 0 ? configuredMaxBytes : CsvFormatReader.MaxRecordSizeBytes;

    internal static long GetMaxPrefetchedBytes(long configuredMaxBytes)
    {
        var maxRecordBytes = GetMaxRecordSizeBytes(configuredMaxBytes);
        return maxRecordBytes > long.MaxValue / MaxPrefetchedBytesMultiplier
            ? long.MaxValue
            : maxRecordBytes * MaxPrefetchedBytesMultiplier;
    }

    private enum SampleCompletion
    {
        Complete,
        UnclosedQuote
    }

    private sealed class QuotedRecordState
    {
        public required string FirstLine { get; init; }
        public required CsvQuoteCursor Cursor { get; init; }
        public required char Delimiter { get; init; }
        public required long MaxRecordSizeBytes { get; init; }
    }

    private sealed class CandidateProbeState
    {
        public required BufferedTextLineReader SampleReader { get; init; }
        public required char Delimiter { get; init; }
        public required long MaxRecordSizeBytes { get; init; }
        public List<string> Records { get; } = new(DelimiterProbeRecordCount);
        public int LineIndex { get; set; }
    }

    private readonly record struct CandidateSample(List<string> Records, SampleCompletion Completion);

    private static async Task<CandidateSample> CollectCandidateRecordsAsync(
        BufferedTextLineReader sampleReader,
        char delimiter,
        CancellationToken cancellationToken)
    {
        var state = new CandidateProbeState
        {
            SampleReader = sampleReader,
            Delimiter = delimiter,
            MaxRecordSizeBytes = GetMaxRecordSizeBytes(sampleReader.MaxRecordBytes)
        };

        while (state.Records.Count < DelimiterProbeRecordCount && state.LineIndex < MaxDelimiterProbePhysicalLines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await sampleReader.PeekLineAsync(state.LineIndex, cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                break;
            }

            state.LineIndex++;
            var completion = await AppendCandidateRecordAsync(state, line, cancellationToken).ConfigureAwait(false);
            if (completion == SampleCompletion.UnclosedQuote)
            {
                return new CandidateSample(state.Records, SampleCompletion.UnclosedQuote);
            }
        }

        return new CandidateSample(state.Records, SampleCompletion.Complete);
    }

    private static async Task<SampleCompletion> AppendCandidateRecordAsync(
        CandidateProbeState state,
        string firstLine,
        CancellationToken cancellationToken)
    {
        var cursor = CsvQuoteCursor.Start.Advance(firstLine, state.Delimiter);
        if (!cursor.InQuotes)
        {
            if (!string.IsNullOrEmpty(firstLine))
            {
                state.Records.Add(firstLine);
            }

            return SampleCompletion.Complete;
        }

        return await AppendQuotedCandidateAsync(state, firstLine, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<SampleCompletion> AppendQuotedCandidateAsync(
        CandidateProbeState state,
        string firstLine,
        CancellationToken cancellationToken)
    {
        var cursor = CsvQuoteCursor.Start.Advance(firstLine, state.Delimiter);
        var builder = new StringBuilder(firstLine);
        long currentSize = Encoding.UTF8.GetByteCount(firstLine);
        while (cursor.InQuotes)
        {
            if (state.LineIndex >= MaxDelimiterProbePhysicalLines)
            {
                return SampleCompletion.UnclosedQuote;
            }

            var nextLine = await state.SampleReader.PeekLineAsync(state.LineIndex, cancellationToken).ConfigureAwait(false);
            if (nextLine == null)
            {
                return SampleCompletion.UnclosedQuote;
            }

            state.LineIndex++;
            var nextBytes = Encoding.UTF8.GetByteCount(nextLine) + 1;
            if (currentSize + nextBytes > state.MaxRecordSizeBytes)
            {
                return SampleCompletion.UnclosedQuote;
            }

            builder.Append('\n');
            builder.Append(nextLine);
            currentSize += nextBytes;
            cursor = cursor.Advance(nextLine, state.Delimiter);
        }

        state.Records.Add(builder.ToString());
        return SampleCompletion.Complete;
    }

    private static int ScoreCandidate(CandidateSample sample, char candidate)
    {
        var records = sample.Records;
        var header = records[0];
        var headerFieldCount = CsvFieldScanner.CountFields(header, candidate);
        var matchingRows = 1;

        for (var i = 1; i < records.Count; i++)
        {
            if (CsvFieldScanner.CountFields(records[i], candidate) == headerFieldCount)
            {
                matchingRows++;
            }
        }

        var matchRate = (matchingRows * 10_000) / records.Count;
        var delimiterOccurrences = header.Count(ch => ch == candidate);
        var unclosedPenalty = sample.Completion == SampleCompletion.UnclosedQuote ? -500_000 : 0;
        return (headerFieldCount > 1 ? 1_000_000 : 0)
            + matchRate
            + (headerFieldCount * 100)
            + delimiterOccurrences
            + unclosedPenalty;
    }

    internal static InvalidOperationException CreateRecordSizeLimitException(long maxRecordSizeBytes)
        => new(
            $"CSV record exceeds maximum size limit of {maxRecordSizeBytes:N0} bytes. "
            + "This may indicate malformed CSV with unbalanced quotes or an exceptionally large record.");

    internal static InvalidOperationException CreatePrefetchSizeLimitException(long maxPrefetchedBytes)
        => new(
            $"CSV sample prefetch exceeds maximum aggregate size limit of {maxPrefetchedBytes:N0} bytes. "
            + "This may indicate malformed CSV with unbalanced quotes or excessively large header/sample lines.");
}

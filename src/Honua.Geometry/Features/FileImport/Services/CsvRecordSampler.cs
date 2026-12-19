// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Core.Features.FileImport.Services;

internal static class CsvRecordSampler
{
    private const int DelimiterProbeRecordCount = 5;
    private const int MaxDelimiterProbePhysicalLines = 64;
    private static readonly char[] _candidateDelimiters = [',', '\t', ';', '|'];

    internal static async Task<BufferedTextLineReader> ReadSampleLinesAsync(
        BoundedTextLineReader lineReader,
        CancellationToken cancellationToken)
    {
        var maxRecordSizeBytes = GetMaxRecordSizeBytes(lineReader.MaxRecordBytes);
        var sampleLines = new List<string>(DelimiterProbeRecordCount + 1);
        var targetCount = DelimiterProbeRecordCount;

        while (sampleLines.Count < targetCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (line, exceededLimit) = await lineReader.ReadLineAsync(maxRecordSizeBytes, cancellationToken)
                .ConfigureAwait(false);
            if (exceededLimit)
            {
                throw CreateRecordSizeLimitException(maxRecordSizeBytes);
            }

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

            sampleLines.Add(line);
        }

        return new BufferedTextLineReader(lineReader, sampleLines);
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
        var (line, exceededLimit) = await lineReader.ReadLineAsync(maxRecordSizeBytes, cancellationToken)
            .ConfigureAwait(false);
        if (exceededLimit)
        {
            throw CreateRecordSizeLimitException(maxRecordSizeBytes);
        }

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

        var builder = new StringBuilder(line);
        long currentSize = Encoding.UTF8.GetByteCount(line);

        while (cursor.InQuotes)
        {
            var remainingBytes = maxRecordSizeBytes - currentSize - 1;
            var (nextLine, nextExceededLimit) = await lineReader.ReadLineAsync(remainingBytes, cancellationToken)
                .ConfigureAwait(false);
            if (nextExceededLimit)
            {
                throw CreateRecordSizeLimitException(maxRecordSizeBytes);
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
            cursor = cursor.Advance(nextLine, delimiter);
        }

        return builder.ToString();
    }

    private static bool IsDeclaredDelimiterLine(string line)
        => line.TrimStart('\uFEFF').TrimEnd('\r', '\n') is { Length: 5 } first
            && first.StartsWith("sep=", StringComparison.OrdinalIgnoreCase);

    private static long GetMaxRecordSizeBytes(long configuredMaxBytes)
        => configuredMaxBytes > 0 ? configuredMaxBytes : CsvFormatReader.MaxRecordSizeBytes;

    private readonly record struct CandidateSample(List<string> Records, bool HasUnclosedQuote);

    private static async Task<CandidateSample> CollectCandidateRecordsAsync(
        BufferedTextLineReader sampleReader,
        char delimiter,
        CancellationToken cancellationToken)
    {
        var maxRecordSizeBytes = GetMaxRecordSizeBytes(sampleReader.MaxRecordBytes);
        var records = new List<string>(DelimiterProbeRecordCount);
        var lineIndex = 0;

        while (records.Count < DelimiterProbeRecordCount && lineIndex < MaxDelimiterProbePhysicalLines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await sampleReader.PeekLineAsync(lineIndex, cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                break;
            }

            lineIndex++;
            var cursor = CsvQuoteCursor.Start.Advance(line, delimiter);
            if (!cursor.InQuotes)
            {
                if (!string.IsNullOrEmpty(line))
                {
                    records.Add(line);
                }

                continue;
            }

            var builder = new StringBuilder(line);
            long currentSize = Encoding.UTF8.GetByteCount(line);
            while (cursor.InQuotes)
            {
                if (lineIndex >= MaxDelimiterProbePhysicalLines)
                {
                    return new CandidateSample(records, HasUnclosedQuote: true);
                }

                var nextLine = await sampleReader.PeekLineAsync(lineIndex, cancellationToken).ConfigureAwait(false);
                if (nextLine == null)
                {
                    return new CandidateSample(records, HasUnclosedQuote: true);
                }

                lineIndex++;
                var nextBytes = Encoding.UTF8.GetByteCount(nextLine) + 1;
                if (currentSize + nextBytes > maxRecordSizeBytes)
                {
                    return new CandidateSample(records, HasUnclosedQuote: true);
                }

                builder.Append('\n');
                builder.Append(nextLine);
                currentSize += nextBytes;
                cursor = cursor.Advance(nextLine, delimiter);
            }

            records.Add(builder.ToString());
        }

        return new CandidateSample(records, HasUnclosedQuote: false);
    }

    private static int ScoreCandidate(CandidateSample sample, char candidate)
    {
        var records = sample.Records;
        var header = records[0];
        var headerFieldCount = CsvFormatReader.ParseCsvRecord(header, candidate).Count;
        var matchingRows = 1;

        for (var i = 1; i < records.Count; i++)
        {
            if (CsvFormatReader.ParseCsvRecord(records[i], candidate).Count == headerFieldCount)
            {
                matchingRows++;
            }
        }

        var matchRate = (matchingRows * 10_000) / records.Count;
        var delimiterOccurrences = header.Count(ch => ch == candidate);
        var unclosedPenalty = sample.HasUnclosedQuote ? -500_000 : 0;
        return (headerFieldCount > 1 ? 1_000_000 : 0)
            + matchRate
            + (headerFieldCount * 100)
            + delimiterOccurrences
            + unclosedPenalty;
    }

    private static InvalidOperationException CreateRecordSizeLimitException(long maxRecordSizeBytes)
        => new(
            $"CSV record exceeds maximum size limit of {maxRecordSizeBytes:N0} bytes. "
            + "This may indicate malformed CSV with unbalanced quotes or an exceptionally large record.");

    internal sealed class BufferedTextLineReader(BoundedTextLineReader inner, List<string> prefetched)
    {
        private int _index;

        public long MaxRecordBytes => inner.MaxRecordBytes;

        public int PrefetchedCount => prefetched.Count;

        public string GetPrefetched(int index) => prefetched[index];

        public void RemoveFirstPrefetched() => prefetched.RemoveAt(0);

        public async Task<string?> PeekLineAsync(int index, CancellationToken cancellationToken)
        {
            var maxRecordSizeBytes = GetMaxRecordSizeBytes(inner.MaxRecordBytes);
            while (prefetched.Count <= index)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (line, exceededLimit) = await inner.ReadLineAsync(maxRecordSizeBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (exceededLimit)
                {
                    throw CreateRecordSizeLimitException(maxRecordSizeBytes);
                }

                if (line == null)
                {
                    return null;
                }

                prefetched.Add(line);
            }

            return prefetched[index];
        }

        public Task<(string? Line, bool ExceededLimit)> ReadLineAsync(long maxBytes, CancellationToken cancellationToken)
        {
            if (_index < prefetched.Count)
            {
                var next = prefetched[_index++];
                return Encoding.UTF8.GetByteCount(next) > maxBytes
                    ? Task.FromResult<(string?, bool)>((null, true))
                    : Task.FromResult<(string?, bool)>((next, false));
            }

            return inner.ReadLineAsync(maxBytes, cancellationToken);
        }
    }

    private readonly struct CsvQuoteCursor
    {
        public bool InQuotes { get; private init; }

        public bool AtFieldStart { get; private init; }

        public static CsvQuoteCursor Start => new() { AtFieldStart = true };

        public CsvQuoteCursor Advance(ReadOnlySpan<char> text, char delimiter)
        {
            var inQuotes = InQuotes;
            var atFieldStart = AtFieldStart;
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        var hasEscapedQuote = i + 1 < text.Length && text[i + 1] == '"';
                        if (hasEscapedQuote)
                        {
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }

                    atFieldStart = false;
                    continue;
                }

                if (ch == delimiter)
                {
                    atFieldStart = true;
                    continue;
                }

                if (ch == '"' && atFieldStart)
                {
                    inQuotes = true;
                    atFieldStart = false;
                    continue;
                }

                atFieldStart = false;
            }

            return new CsvQuoteCursor { InQuotes = inQuotes, AtFieldStart = atFieldStart };
        }
    }
}

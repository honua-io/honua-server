// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services;

internal static class WktFormatReader
{
    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, WktReadOptions.Default, cancellationToken);

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        WktGeometryDiagnostics? diagnostics,
        CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, new WktReadOptions { Diagnostics = diagnostics }, cancellationToken);

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        WktReadOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var effectiveLimit = options.MaxRecordBytes > 0
            ? options.MaxRecordBytes
            : ImportLimits.Default.MaxSingleFeatureBytes;
        using var reader = new StreamReader(stream, leaveOpen: true);
        var lineReader = new BoundedTextLineReader(reader, effectiveLimit);
        var accumulator = new WktRecordAccumulator(new WktRecordParser(options), effectiveLimit);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await ReadNextLineOrThrowAsync(lineReader, effectiveLimit, cancellationToken)
                .ConfigureAwait(false);
            if (line == null)
            {
                break;
            }

            var (broken, completed) = accumulator.ConsumeLine(line);
            if (broken != null)
            {
                yield return broken;
            }

            if (completed != null)
            {
                yield return completed;
            }
        }

        if (accumulator.FlushRemaining() is { } trailing)
        {
            yield return trailing;
        }
    }

    private sealed class WktRecordAccumulator(WktRecordParser parser, long effectiveLimit)
    {
        private readonly StringBuilder _buffer = new();
        private long _accumulatedBytes;
        private int _depth;
        private bool _sawParen;
        private bool _isIncompletePrefix;
        private bool _nestsTaggedGeometries;

        public (IFeature? Broken, IFeature? Completed) ConsumeLine(string line)
        {
            var broken = _depth > 0 && !_nestsTaggedGeometries && StartsWithWktRecordPrefix(line)
                ? Flush()
                : null;
            if (WouldExceedLimit(line))
            {
                throw new InvalidDataException(
                    $"WKT record exceeds maximum size limit of {effectiveLimit:N0} bytes.");
            }

            var completed = TryAppend(line) && ShouldFlush() ? Flush() : null;
            return (broken, completed);
        }

        public IFeature? FlushRemaining() => _buffer.Length > 0 ? Flush() : null;

        private bool WouldExceedLimit(string line)
            => _accumulatedBytes + Encoding.UTF8.GetByteCount(line) + (_buffer.Length > 0 ? 1L : 0L) > effectiveLimit;

        private bool TryAppend(string line)
        {
            if (_buffer.Length == 0 && string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            _accumulatedBytes += AppendRecordLine(_buffer, line);
            if (!_sawParen && line.IndexOfAny(['(', ')']) >= 0)
            {
                _sawParen = true;
                _nestsTaggedGeometries = NestsTaggedGeometries(_buffer);
            }

            _depth += ParenDelta(line);

            // A blank line leaves the record's prefix as it was.
            if (!_sawParen && !string.IsNullOrWhiteSpace(line))
            {
                _isIncompletePrefix = IsIncompleteWktPrefix(_buffer);
            }

            return true;
        }

        private bool ShouldFlush()
            => _sawParen ? _depth <= 0 : !_isIncompletePrefix;

        private IFeature? Flush()
        {
            var feature = parser.Parse(_buffer.ToString().Trim());
            _buffer.Clear();
            _accumulatedBytes = 0;
            _depth = 0;
            _sawParen = false;
            _isIncompletePrefix = false;
            _nestsTaggedGeometries = false;
            return feature;
        }
    }

    private static readonly HashSet<string> WktGeometryKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "POINT", "LINESTRING", "POLYGON", "MULTIPOINT",
        "MULTILINESTRING", "MULTIPOLYGON", "GEOMETRYCOLLECTION",
        "CIRCULARSTRING", "COMPOUNDCURVE", "CURVEPOLYGON",
        "MULTICURVE", "MULTISURFACE", "TRIANGLE", "TIN",
        "POLYHEDRALSURFACE"
    };

    // Their members carry their own keyword, so a line that starts with one is not a new record.
    private static readonly HashSet<string> TaggedMemberKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "GEOMETRYCOLLECTION", "COMPOUNDCURVE", "CURVEPOLYGON", "MULTICURVE", "MULTISURFACE"
    };

    private static bool IsIncompleteWktPrefix(StringBuilder buffer)
    {
        var text = StripEwktSridPrefix(buffer.ToString().Trim());
        if (text is null)
        {
            return false;
        }

        if (text.Length == 0)
        {
            return true;
        }

        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2 || !WktGeometryKeywords.Contains(WithoutDimensionSuffix(parts[0])))
        {
            return false;
        }

        return parts.Length == 1 || parts[1].ToUpperInvariant() is "Z" or "M" or "ZM";
    }

    private static bool NestsTaggedGeometries(StringBuilder buffer)
    {
        var text = StripEwktSridPrefix(buffer.ToString().TrimStart());
        return text is not null && TaggedMemberKeywords.Contains(ReadLeadingKeyword(text));
    }

    private static bool StartsWithWktRecordPrefix(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed.StartsWith("SRID=", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var keyword = ReadLeadingKeyword(trimmed);
        return keyword.Length > 0 && WktGeometryKeywords.Contains(keyword);
    }

    private static string ReadLeadingKeyword(string trimmed)
    {
        var end = 0;
        while (end < trimmed.Length && char.IsAsciiLetter(trimmed[end]))
        {
            end++;
        }

        if (end == 0)
        {
            return string.Empty;
        }

        return end == trimmed.Length || char.IsWhiteSpace(trimmed[end]) || trimmed[end] == '('
            ? WithoutDimensionSuffix(trimmed[..end])
            : string.Empty;
    }

    private static string WithoutDimensionSuffix(string keyword)
        => keyword.TrimEnd('Z', 'z', 'M', 'm');

    // Strips an optional EWKT SRID header, returning null when the input cannot be an incomplete prefix.
    private static string? StripEwktSridPrefix(string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        if (!text.StartsWith("SRID=", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        var semicolon = text.IndexOf(';');
        return semicolon < 0 ? null : text[(semicolon + 1)..].Trim();
    }

    private static async Task<string?> ReadNextLineOrThrowAsync(
        BoundedTextLineReader lineReader,
        long remainingBytes,
        CancellationToken cancellationToken)
    {
        var (line, exceededLimit) = await lineReader.ReadLineAsync(remainingBytes, cancellationToken)
            .ConfigureAwait(false);
        if (exceededLimit)
        {
            throw new InvalidDataException(
                $"WKT record exceeds maximum size limit of {lineReader.MaxRecordBytes:N0} bytes.");
        }

        return line;
    }

    private static long AppendRecordLine(StringBuilder buffer, string line)
    {
        long added = Encoding.UTF8.GetByteCount(line);
        if (buffer.Length > 0)
        {
            buffer.Append('\n');
            added++;
        }

        buffer.Append(line);
        return added;
    }

    private sealed class WktRecordParser(WktReadOptions options)
    {
        private readonly WKTReader _wktReader = new();
        private readonly WKBReader _wkbReader = GeometryValueParser.CreateWkbReader();

        public IFeature? Parse(string text)
        {
            if (text.Length == 0)
            {
                return null;
            }

            if (GeometryValueParser.VertexLimitReason(text, options.MaxVertices) is { } reason)
            {
                return new RejectedSourceRow(new AttributesTable(), ImportRowCategories.GeometryTooLarge, reason);
            }

            if (GeometryValueParser.TryParse(text, _wktReader, _wkbReader) is { } geometry)
            {
                return new Feature(geometry, new AttributesTable());
            }

            // A non-empty record that parses to nothing is unparseable content (bad WKT, a stray
            // header line, a truncated multi-line tail). Record it so the import surfaces a warning
            // instead of silently dropping the record.
            options.Diagnostics?.RecordUnparseableRecord();
            return null;
        }
    }

    private static int ParenDelta(string line)
    {
        var delta = 0;
        foreach (var ch in line)
        {
            if (ch == '(')
                delta++;
            else if (ch == ')')
                delta--;
        }

        return delta;
    }
}

internal sealed class WktReadOptions
{
    public static WktReadOptions Default { get; } = new();

    public WktGeometryDiagnostics? Diagnostics { get; init; }

    public long MaxRecordBytes { get; init; } = ImportLimits.Default.MaxSingleFeatureBytes;

    public int MaxVertices { get; init; } = ImportLimits.Default.MaxVertices;
}

internal sealed class WktGeometryDiagnostics
{
    public int UnparseableRecords { get; private set; }

    public void RecordUnparseableRecord() => UnparseableRecords++;
}

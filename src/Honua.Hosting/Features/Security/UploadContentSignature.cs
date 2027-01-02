// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Frozen;

namespace Honua.Infrastructure.Security;

// Uploads are parsed as data and never executed, so the content check refuses real executables and
// content that contradicts the declared format, not text that happens to begin like a script.
internal static class UploadContentSignature
{
    internal const string MaliciousSignatureMessage = "File contains a potentially malicious signature.";
    internal const string NotTextMessage = "File content is not text, but its extension names a text format.";

    private const int DosHeaderLength = 0x40;
    private const int PeHeaderOffsetField = 0x3C;
    private const int MinimumPeHeaderOffset = 4;

    private static readonly byte[] _elfSignature = [0x7F, (byte)'E', (byte)'L', (byte)'F'];
    private static readonly byte[] _dosSignature = [(byte)'M', (byte)'Z'];
    private static readonly byte[] _peSignature = [(byte)'P', (byte)'E', 0, 0];
    private static readonly byte[][] _unicodeByteOrderMarks =
    [
        [0xFF, 0xFE],
        [0xFE, 0xFF],
        [0x00, 0x00, 0xFE, 0xFF],
    ];

    // A text data file may start with any of these (a CSV column named "Dim ension"), so they are
    // refused only for binary formats, which never start with them. "MZ" covers an executable whose
    // PE header lies beyond the inspected prefix; in a text format the DOS header's NULs refuse it.
    private static readonly byte[][] _binaryFormatRefusedPrefixes =
    [
        "MZ"u8.ToArray(),
        "#!/"u8.ToArray(),
        "@echo"u8.ToArray(),
        "Dim "u8.ToArray(),
    ];

    private static readonly FrozenSet<string> _textDataExtensions = new[]
        {
            ".csv", ".tsv", ".txt", ".json", ".geojson", ".esrijson", ".kml", ".gml", ".gpx", ".wkt", ".xml", ".mif", ".mid",
        }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static FileValidationResult Validate(ReadOnlySpan<byte> prefix, string fileName)
    {
        if (prefix.StartsWith(_elfSignature) || IsPortableExecutable(prefix))
        {
            return FileValidationResult.Invalid(MaliciousSignatureMessage);
        }

        if (!_textDataExtensions.Contains(Path.GetExtension(fileName)))
        {
            return StartsWithRefusedPrefix(prefix)
                ? FileValidationResult.Invalid(MaliciousSignatureMessage)
                : FileValidationResult.Valid();
        }

        return IsText(prefix) ? FileValidationResult.Valid() : FileValidationResult.Invalid(NotTextMessage);
    }

    public static UploadContentSignatureScanner CreateScanner(string fileName, long scanLimit)
        => new(fileName, _textDataExtensions.Contains(Path.GetExtension(fileName)), scanLimit);

    internal static bool IsElf(ReadOnlySpan<byte> prefix) => prefix.StartsWith(_elfSignature);

    internal static bool HasDosSignature(ReadOnlySpan<byte> prefix) => prefix.StartsWith(_dosSignature);

    internal static bool TryReadPeHeaderOffset(ReadOnlySpan<byte> header, out int peHeaderOffset)
    {
        if (header.Length < DosHeaderLength || !header.StartsWith(_dosSignature))
        {
            peHeaderOffset = -1;
            return false;
        }

        peHeaderOffset = BinaryPrimitives.ReadInt32LittleEndian(header[PeHeaderOffsetField..]);
        return peHeaderOffset >= MinimumPeHeaderOffset;
    }

    internal static bool MatchesPeSignature(ReadOnlySpan<byte> bytes)
        => bytes.SequenceEqual(_peSignature);

    internal static bool HasRefusedBinaryPrefix(ReadOnlySpan<byte> prefix) => StartsWithRefusedPrefix(prefix);

    internal static bool HasUnicodeByteOrderMark(ReadOnlySpan<byte> prefix)
    {
        foreach (var byteOrderMark in _unicodeByteOrderMarks)
        {
            if (prefix.StartsWith(byteOrderMark))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPortableExecutable(ReadOnlySpan<byte> prefix)
    {
        return TryReadPeHeaderOffset(prefix, out var peHeaderOffset)
               && peHeaderOffset <= prefix.Length - _peSignature.Length
               && prefix.Slice(peHeaderOffset, _peSignature.Length).SequenceEqual(_peSignature);
    }

    private static bool StartsWithRefusedPrefix(ReadOnlySpan<byte> prefix)
    {
        foreach (var signature in _binaryFormatRefusedPrefixes)
        {
            if (prefix.StartsWith(signature))
            {
                return true;
            }
        }

        return false;
    }

    // UTF-16 and UTF-32 text carries NULs, so text is content with a Unicode byte order mark, no
    // NULs at all, or NULs only in alternate bytes as BOM-less UTF-16 has.
    private static bool IsText(ReadOnlySpan<byte> prefix)
    {
        if (HasUnicodeByteOrderMark(prefix))
        {
            return true;
        }

        var firstNul = prefix.IndexOf((byte)0);
        return firstNul < 0 || HasNulsOnlyAtParity(prefix, firstNul % 2);
    }

    private static bool HasNulsOnlyAtParity(ReadOnlySpan<byte> prefix, int parity)
    {
        for (var index = 1 - parity; index < prefix.Length; index += 2)
        {
            if (prefix[index] == 0)
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed class UploadContentSignatureScanner
{
    private const int HeaderSize = 0x40;
    private const int PeSignatureLength = 4;

    private readonly string _fileName;
    private readonly bool _isTextFormat;
    private readonly long _scanLimit;
    private readonly byte[] _header = new byte[HeaderSize];
    private readonly byte[] _peBytes = new byte[PeSignatureLength];
    private int _headerCount;
    private long _totalBytes;
    private bool _headerEvaluated;
    private bool _hasUnicodeBom;
    private bool _sawNulAtEven;
    private bool _sawNulAtOdd;
    private long _peHeaderOffset = -1;
    private int _peBytesRead;
    private FileValidationResult? _earlyFailure;

    public UploadContentSignatureScanner(string fileName, bool isTextFormat, long scanLimit)
    {
        _fileName = fileName;
        _isTextFormat = isTextFormat;
        _scanLimit = scanLimit;
    }

    public bool IsComplete
        => _earlyFailure is not null
           || (_headerEvaluated && !NeedsPeBytes && (!_isTextFormat || _hasUnicodeBom || (_sawNulAtEven && _sawNulAtOdd)));

    private bool NeedsPeBytes => _peHeaderOffset >= 0 && _peBytesRead < PeSignatureLength;

    public void Advance(ReadOnlySpan<byte> chunk)
    {
        if (_earlyFailure is not null || chunk.IsEmpty)
        {
            return;
        }

        var chunkStart = _totalBytes;
        var remaining = chunk;
        var remainingOffset = chunkStart;

        if (!_headerEvaluated)
        {
            var take = Math.Min(HeaderSize - _headerCount, chunk.Length);
            chunk[..take].CopyTo(_header.AsSpan(_headerCount));
            _headerCount += take;
            remaining = chunk[take..];
            remainingOffset += take;

            if (_headerCount == HeaderSize)
            {
                EvaluateHeader();
            }
        }

        if (_earlyFailure is null && _headerEvaluated && NeedsPeBytes && !remaining.IsEmpty)
        {
            CapturePeBytes(remainingOffset, remaining);
        }

        if (_earlyFailure is null && _isTextFormat && !_hasUnicodeBom)
        {
            TrackNulParity(chunkStart, chunk);
        }

        _totalBytes += chunk.Length;
    }

    public FileValidationResult Complete()
    {
        if (_earlyFailure is not null)
        {
            return _earlyFailure;
        }

        if (_totalBytes == 0)
        {
            return FileValidationResult.Invalid("File appears to be empty or cannot be read.");
        }

        if (!_headerEvaluated)
        {
            return UploadContentSignature.Validate(_header.AsSpan(0, _headerCount), _fileName);
        }

        if (_isTextFormat && !_hasUnicodeBom && _sawNulAtEven && _sawNulAtOdd)
        {
            return FileValidationResult.Invalid(UploadContentSignature.NotTextMessage);
        }

        return FileValidationResult.Valid();
    }

    private void EvaluateHeader()
    {
        _headerEvaluated = true;
        var header = _header.AsSpan(0, HeaderSize);

        if (UploadContentSignature.IsElf(header)
            || (!_isTextFormat && UploadContentSignature.HasRefusedBinaryPrefix(header)))
        {
            _earlyFailure = FileValidationResult.Invalid(UploadContentSignature.MaliciousSignatureMessage);
            return;
        }

        if (_isTextFormat)
        {
            _hasUnicodeBom = UploadContentSignature.HasUnicodeByteOrderMark(header);
        }

        if (UploadContentSignature.TryReadPeHeaderOffset(header, out var peOffset)
            && peOffset <= _scanLimit - PeSignatureLength)
        {
            _peHeaderOffset = peOffset;
            CapturePeBytes(0, header);
        }
    }

    private void CapturePeBytes(long sliceOffset, ReadOnlySpan<byte> slice)
    {
        var overlapStart = Math.Max(sliceOffset, _peHeaderOffset);
        var overlapEnd = Math.Min(sliceOffset + slice.Length, _peHeaderOffset + PeSignatureLength);
        if (overlapStart >= overlapEnd)
        {
            return;
        }

        var count = (int)(overlapEnd - overlapStart);
        var srcStart = (int)(overlapStart - sliceOffset);
        var dstStart = (int)(overlapStart - _peHeaderOffset);
        slice.Slice(srcStart, count).CopyTo(_peBytes.AsSpan(dstStart));
        _peBytesRead += count;

        if (_peBytesRead == PeSignatureLength && UploadContentSignature.MatchesPeSignature(_peBytes))
        {
            _earlyFailure = FileValidationResult.Invalid(UploadContentSignature.MaliciousSignatureMessage);
        }
    }

    private void TrackNulParity(long sliceOffset, ReadOnlySpan<byte> slice)
    {
        for (var i = 0; i < slice.Length; i++)
        {
            if (slice[i] != 0)
            {
                continue;
            }

            if (((sliceOffset + i) & 1L) == 0)
            {
                _sawNulAtEven = true;
            }
            else
            {
                _sawNulAtOdd = true;
            }
        }
    }
}

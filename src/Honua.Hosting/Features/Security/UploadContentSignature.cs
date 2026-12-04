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

    private static bool IsPortableExecutable(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < DosHeaderLength || !prefix.StartsWith(_dosSignature))
        {
            return false;
        }

        var peHeaderOffset = BinaryPrimitives.ReadInt32LittleEndian(prefix[PeHeaderOffsetField..]);
        return peHeaderOffset >= MinimumPeHeaderOffset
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
        foreach (var byteOrderMark in _unicodeByteOrderMarks)
        {
            if (prefix.StartsWith(byteOrderMark))
            {
                return true;
            }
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

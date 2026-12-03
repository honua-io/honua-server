// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

// A byte order mark decides; otherwise the caller's encoding option; otherwise UTF-8 when every byte
// is valid UTF-8, else Windows-1252, the code page Excel on Windows saves CSV in, reported as a warning.
// Decoding is strict, so invalid bytes fail the import instead of becoming U+FFFD.
internal static class CsvTextEncoding
{

    private static readonly (byte[] Mark, int CodePage)[] _byteOrderMarks =
    [
        ([0xFF, 0xFE, 0x00, 0x00], 12000),
        ([0x00, 0x00, 0xFE, 0xFF], 12001),
        ([0xEF, 0xBB, 0xBF], 65001),
        ([0xFF, 0xFE], 1200),
        ([0xFE, 0xFF], 1201)
    ];

    internal static async Task<ImportTextEncodingChoice> ResolveAsync(
        Stream stream,
        string? requestedEncoding,
        CancellationToken cancellationToken)
    {
        if (!stream.CanSeek)
        {
            return new ImportTextEncodingChoice(Strict(requestedEncoding is null ? ImportTextEncodings.Utf8 : Requested(requestedEncoding)));
        }

        var start = stream.Position;
        try
        {
            if (await ReadByteOrderMarkAsync(stream, cancellationToken).ConfigureAwait(false) is { } marked)
            {
                return new ImportTextEncodingChoice(Strict(marked));
            }

            if (requestedEncoding is not null)
            {
                return new ImportTextEncodingChoice(Strict(Requested(requestedEncoding)));
            }

            stream.Position = start;
            var detected = await ImportTextEncodings.DetectUtf8OrWindows1252Async(stream, cancellationToken).ConfigureAwait(false);
            return detected with { Encoding = Strict(detected.Encoding) };
        }
        finally
        {
            stream.Position = start;
        }
    }

    private static Encoding Requested(string requestedEncoding)
        => ImportTextEncodings.FromName(requestedEncoding)
            ?? throw new CsvImportOptionsException(
                $"The CSV encoding '{requestedEncoding.Trim()}' is not supported. "
                + "Use an encoding name such as utf-8, windows-1252, iso-8859-1 or shift_jis, or a code page number such as 1252.");

    private static Encoding Strict(Encoding encoding)
        => ImportTextEncodings.Strict(
            encoding,
            $"The CSV text is not valid {encoding.WebName}. Save the file as UTF-8, or import it again with the encoding option set to the encoding it was saved in.");

    private static async Task<Encoding?> ReadByteOrderMarkAsync(Stream stream, CancellationToken cancellationToken)
    {
        var head = new byte[4];
        var length = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        foreach (var (mark, codePage) in _byteOrderMarks)
        {
            if (length >= mark.Length && head.AsSpan(0, mark.Length).SequenceEqual(mark))
            {
                return ImportTextEncodings.FromCodePage(codePage);
            }
        }

        return null;
    }
}

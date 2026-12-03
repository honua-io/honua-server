// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

internal sealed record CsvEncodingChoice(Encoding Encoding)
{
    public string? FallbackEncodingName { get; init; }
}

// A byte order mark decides; otherwise the caller's encoding option; otherwise UTF-8 when every byte
// is valid UTF-8, else Windows-1252, the code page Excel on Windows saves CSV in, reported as a warning.
// Decoding is strict, so invalid bytes fail the import instead of becoming U+FFFD.
internal static class CsvTextEncoding
{
    private const int ScanBufferBytes = 64 * 1024;
    private const string FallbackEncodingName = "windows-1252";

    private static readonly (byte[] Mark, int CodePage)[] _byteOrderMarks =
    [
        ([0xFF, 0xFE, 0x00, 0x00], 12000),
        ([0x00, 0x00, 0xFE, 0xFF], 12001),
        ([0xEF, 0xBB, 0xBF], 65001),
        ([0xFF, 0xFE], 1200),
        ([0xFE, 0xFF], 1201)
    ];

    internal static async Task<CsvEncodingChoice> ResolveAsync(
        Stream stream,
        string? requestedEncoding,
        CancellationToken cancellationToken)
    {
        if (!stream.CanSeek)
        {
            return new CsvEncodingChoice(Strict(requestedEncoding is null ? ImportTextEncodings.Utf8 : Requested(requestedEncoding)));
        }

        var start = stream.Position;
        try
        {
            if (await ReadByteOrderMarkAsync(stream, cancellationToken).ConfigureAwait(false) is { } marked)
            {
                return new CsvEncodingChoice(Strict(marked));
            }

            if (requestedEncoding is not null)
            {
                return new CsvEncodingChoice(Strict(Requested(requestedEncoding)));
            }

            stream.Position = start;
            return await IsUtf8Async(stream, cancellationToken).ConfigureAwait(false)
                ? new CsvEncodingChoice(Strict(ImportTextEncodings.Utf8))
                : new CsvEncodingChoice(Strict(ImportTextEncodings.Windows1252)) { FallbackEncodingName = FallbackEncodingName };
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

    private static async Task<bool> IsUtf8Async(Stream stream, CancellationToken cancellationToken)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var decoder = utf8.GetDecoder();
        var buffer = new byte[ScanBufferBytes];
        var chars = new char[utf8.GetMaxCharCount(ScanBufferBytes)];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                decoder.GetChars(buffer, 0, read, chars, 0, flush: false);
            }

            decoder.GetChars([], 0, 0, chars, 0, flush: true);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}

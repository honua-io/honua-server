// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text;

namespace Honua.Core.Features.FileImport.Services;

internal sealed record ImportTextEncodingChoice(Encoding Encoding)
{
    public string? FallbackEncodingName { get; init; }

    // The encoding the file declared but its bytes do not match, so the fallback was read instead.
    public string? MismatchedDeclaredName { get; init; }
}

// Every import host reaches the Windows and East Asian code pages through this class, so the code-pages
// provider is registered once, before the first lookup, whichever host runs the import. The provider
// ships in the shared framework and is referenced statically, so trimming and Native AOT keep its tables.
internal static class ImportTextEncodings
{
    private const int Utf8CodePage = 65001;
    private const int Windows1252CodePage = 1252;
    private const int IsoLatinCodePageBase = 28590;
    private const int ScanBufferBytes = 64 * 1024;
    private const int FlushBufferChars = 4;
    private const string Windows1252Name = "windows-1252";

    static ImportTextEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    internal static Encoding Windows1252 => Encoding.GetEncoding(Windows1252CodePage);

    internal static Encoding Utf8 => Encoding.GetEncoding(Utf8CodePage);

    internal static Encoding? FromCodePage(int codePage)
    {
        try
        {
            return Encoding.GetEncoding(codePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Accepts encoding names (utf-8, windows-1252, shift_jis), code page numbers (1252, 932) and the
    // spellings shapefile .cpg files use (ANSI 1252, CP1252, UTF8, 88591 for ISO 8859-1).
    internal static Encoding? FromName(string declaredName)
    {
        var name = declaredName.Trim();
        if (CodePageNumber(name) is { } codePage)
        {
            return FromCodePage(codePage);
        }

        if (name.Equals("UTF8", StringComparison.OrdinalIgnoreCase))
        {
            return Utf8;
        }

        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // The decoder fails on bytes that are not valid in the encoding instead of storing U+FFFD.
    internal static Encoding Strict(Encoding encoding, string invalidTextMessage)
        => Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, new RejectingDecoderFallback(invalidTextMessage));

    internal static Encoding StrictExceptionEncoding(Encoding encoding)
        => Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    // Text that declares no encoding is UTF-8 when every byte is valid UTF-8; otherwise it is read as
    // Windows-1252, the code page Windows tools save in, and the choice is reported to the caller.
    internal static async Task<ImportTextEncodingChoice> DetectUtf8OrWindows1252Async(
        Stream stream,
        CancellationToken cancellationToken)
        => await IsUtf8Async(stream, cancellationToken).ConfigureAwait(false)
            ? new ImportTextEncodingChoice(Utf8)
            : new ImportTextEncodingChoice(Windows1252) { FallbackEncodingName = Windows1252Name };

    // Declared text whose bytes are not valid in the declared encoding is read as Windows-1252 and reported,
    // instead of storing U+FFFD for every character the declared decoder cannot read.
    internal static async Task<ImportTextEncodingChoice> ConfirmDeclaredAsync(
        Stream stream,
        Encoding declared,
        CancellationToken cancellationToken)
        => declared.IsSingleByte && declared.CodePage != Encoding.ASCII.CodePage || await DecodesStrictlyAsync(stream, declared, cancellationToken).ConfigureAwait(false)
            ? new ImportTextEncodingChoice(declared)
            : new ImportTextEncodingChoice(Windows1252) { FallbackEncodingName = Windows1252Name, MismatchedDeclaredName = declared.WebName };

    // Returns the length of valid UTF-8 bytes at the start of a DBF character field, dropping a
    // single incomplete multibyte sequence cut at the field boundary; null when any byte is invalid.
    internal static int? ValidUtf8PrefixLength(ReadOnlySpan<byte> bytes)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            var status = Rune.DecodeFromUtf8(bytes[offset..], out _, out var consumed);
            if (status == OperationStatus.Done)
            {
                offset += consumed;
                continue;
            }

            return status == OperationStatus.NeedMoreData ? offset : null;
        }

        return bytes.Length;
    }

    internal static bool IsValidFieldBytes(ReadOnlySpan<byte> bytes, Decoder strictDecoder, Span<char> charBuffer)
    {
        strictDecoder.Reset();
        try
        {
            strictDecoder.Convert(bytes, charBuffer, flush: false, out _, out _, out _);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    internal static bool IsValidCompleteBytes(ReadOnlySpan<byte> bytes, Decoder strictDecoder, Span<char> charBuffer)
    {
        strictDecoder.Reset();
        try
        {
            strictDecoder.Convert(bytes, charBuffer, flush: true, out _, out _, out _);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    // Decodes a DBF character field whose final multibyte character was cut at the field boundary,
    // dropping the incomplete trailing bytes; returns null when the field is complete or invalid.
    internal static string? DecodeCutMultibyteField(ReadOnlySpan<byte> bytes, Decoder strictDecoder, Span<char> charBuffer)
    {
        strictDecoder.Reset();
        int charsUsed;
        try
        {
            strictDecoder.Convert(bytes, charBuffer, flush: false, out _, out charsUsed, out _);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        Span<char> tailChars = stackalloc char[FlushBufferChars];
        try
        {
            strictDecoder.Convert([], tailChars, flush: true, out _, out _, out _);
            return null;
        }
        catch (DecoderFallbackException)
        {
            return new string(charBuffer[..charsUsed]).TrimEnd(' ', '\0');
        }
    }

    private static Task<bool> IsUtf8Async(Stream stream, CancellationToken cancellationToken)
        => DecodesStrictlyAsync(stream, Utf8, cancellationToken);

    private static async Task<bool> DecodesStrictlyAsync(Stream stream, Encoding encoding, CancellationToken cancellationToken)
    {
        var strict = StrictExceptionEncoding(encoding);
        var decoder = strict.GetDecoder();
        var buffer = new byte[ScanBufferBytes];
        var chars = new char[strict.GetMaxCharCount(ScanBufferBytes)];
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

    private static int? CodePageNumber(string name)
    {
        var digits = StripPrefix(StripPrefix(name, "ANSI"), "CP").Trim();
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)
            || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        return digits.Length is 5 or 6 && digits.StartsWith("8859", StringComparison.Ordinal)
            ? IsoLatinCodePageBase + int.Parse(digits.AsSpan(4), CultureInfo.InvariantCulture)
            : number;
    }

    private static string StripPrefix(string name, string prefix)
        => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..].TrimStart(' ', '_', '-') : name;

    private sealed class RejectingDecoderFallback(string invalidTextMessage) : DecoderFallback
    {
        public override int MaxCharCount => 0;

        public override DecoderFallbackBuffer CreateFallbackBuffer() => new RejectingBuffer(invalidTextMessage);

        private sealed class RejectingBuffer(string invalidTextMessage) : DecoderFallbackBuffer
        {
            public override int Remaining => 0;

            public override bool Fallback(byte[] bytesUnknown, int index) => throw new InvalidDataException(invalidTextMessage);

            public override char GetNextChar() => '\0';

            public override bool MovePrevious() => false;
        }
    }
}

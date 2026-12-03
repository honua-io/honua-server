// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Core.Features.FileImport.Services;

// Every import host reaches the Windows and East Asian code pages through this class, so the code-pages
// provider is registered once, before the first lookup, whichever host runs the import. The provider
// ships in the shared framework and is referenced statically, so trimming and Native AOT keep its tables.
internal static class ImportTextEncodings
{
    private const int Utf8CodePage = 65001;
    private const int Windows1252CodePage = 1252;
    private const int IsoLatinCodePageBase = 28590;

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

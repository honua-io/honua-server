// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;

namespace Honua.Core.Features.FileImport.Services;

// The .cpg file names the DBF text encoding; without one, the DBF language driver byte does. A declared
// encoding this server cannot read fails the import, because decoding with another one corrupts the text.
// With nothing declared, the DBF records are read as UTF-8 when valid, otherwise as Windows-1252, reported to the caller.
// A declared multibyte encoding, such as UTF-8, whose records hold invalid bytes is read as Windows-1252 and reported.
internal static class ShapefileTextEncoding
{
    private const int LanguageDriverOffset = 29;
    private const int HeaderLengthOffset = 8;
    private const int MaxQuotedCpgLength = 40;
    private const int MaxCpgBytes = 256;
    private const byte NoLanguageDriver = 0x00;

    private static readonly FrozenDictionary<byte, int> _languageDriverCodePages = new Dictionary<byte, int>
    {
        [0x01] = 437,
        [0x02] = 850,
        [0x03] = 1252,
        [0x04] = 10000,
        [0x08] = 865,
        [0x09] = 437,
        [0x0A] = 850,
        [0x0B] = 437,
        [0x0D] = 437,
        [0x0E] = 850,
        [0x0F] = 437,
        [0x10] = 850,
        [0x11] = 437,
        [0x12] = 850,
        [0x13] = 932,
        [0x14] = 850,
        [0x15] = 437,
        [0x16] = 850,
        [0x17] = 865,
        [0x18] = 437,
        [0x19] = 437,
        [0x1A] = 850,
        [0x1B] = 437,
        [0x1C] = 863,
        [0x1D] = 850,
        [0x1F] = 852,
        [0x22] = 852,
        [0x23] = 852,
        [0x24] = 860,
        [0x25] = 850,
        [0x26] = 866,
        [0x37] = 850,
        [0x40] = 852,
        [0x4D] = 936,
        [0x4E] = 949,
        [0x4F] = 950,
        [0x50] = 874,
        [0x57] = 1252,
        [0x58] = 1252,
        [0x59] = 1252,
        [0x64] = 852,
        [0x65] = 866,
        [0x66] = 865,
        [0x67] = 861,
        [0x6A] = 737,
        [0x6B] = 857,
        [0x6C] = 863,
        [0x78] = 950,
        [0x79] = 949,
        [0x7A] = 936,
        [0x7B] = 932,
        [0x7C] = 874,
        [0x86] = 737,
        [0x87] = 852,
        [0x88] = 857,
        [0x96] = 10007,
        [0x97] = 10029,
        [0x98] = 10006,
        [0xC8] = 1250,
        [0xC9] = 1251,
        [0xCA] = 1254,
        [0xCB] = 1253,
        [0xCC] = 1257
    }.ToFrozenDictionary();

    internal static async Task<ImportTextEncodingChoice> ResolveAsync(string shapefilePath, CancellationToken cancellationToken)
    {
        var dbfPath = Path.ChangeExtension(shapefilePath, ".dbf");
        var declared = Declared(shapefilePath);
        await using var records = await OpenRecordsAsync(dbfPath, cancellationToken).ConfigureAwait(false);
        if (records is null)
        {
            return new ImportTextEncodingChoice(declared ?? ImportTextEncodings.Utf8);
        }

        return declared is null
            ? await ImportTextEncodings.DetectUtf8OrWindows1252Async(records, cancellationToken).ConfigureAwait(false)
            : await ImportTextEncodings.ConfirmDeclaredAsync(records, declared, cancellationToken).ConfigureAwait(false);
    }

    private static Encoding? Declared(string shapefilePath)
    {
        var cpgPath = Path.ChangeExtension(shapefilePath, ".cpg");
        var declaredName = File.Exists(cpgPath) ? ReadDeclaredName(cpgPath) : string.Empty;
        if (declaredName.Length > 0)
        {
            return ImportTextEncodings.FromName(declaredName)
                ?? throw new InvalidDataException(
                    $"The shapefile's .cpg file declares the text encoding '{ImportMessageText.Excerpt(declaredName, MaxQuotedCpgLength)}', which this server cannot read. "
                    + "Save the shapefile as UTF-8 or set the .cpg file to a code page such as 1252.");
        }

        return FromLanguageDriver(ReadLanguageDriverId(Path.ChangeExtension(shapefilePath, ".dbf")));
    }

    private static Encoding? FromLanguageDriver(byte languageDriverId)
    {
        if (languageDriverId == NoLanguageDriver)
        {
            return null;
        }

        return _languageDriverCodePages.TryGetValue(languageDriverId, out var codePage)
            && ImportTextEncodings.FromCodePage(codePage) is { } encoding
                ? encoding
                : throw new InvalidDataException(
                    $"The shapefile's .dbf declares language driver 0x{languageDriverId:X2}, which this server cannot read. "
                    + "Add a .cpg file naming the text encoding, for example UTF-8 or 1252.");
    }

    // A .cpg holds one encoding name, sometimes saved with a UTF-8 byte order mark; only its start is
    // read, and a longer file is quoted back truncated.
    private static string ReadDeclaredName(string cpgPath)
    {
        using var cpg = File.OpenRead(cpgPath);
        var head = new byte[MaxCpgBytes];
        var length = cpg.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        var text = head.AsSpan(0, length);
        if (text.StartsWith(Encoding.UTF8.Preamble))
        {
            text = text[Encoding.UTF8.Preamble.Length..];
        }

        return Encoding.ASCII.GetString(text).Trim();
    }

    // The DBF positioned at its first record, or null when the file is too short to hold a header.
    private static async Task<FileStream?> OpenRecordsAsync(string dbfPath, CancellationToken cancellationToken)
    {
        var dbf = File.OpenRead(dbfPath);
        var header = new byte[HeaderLengthOffset + sizeof(ushort)];
        var length = await dbf.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (length < header.Length)
        {
            await dbf.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        dbf.Position = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(HeaderLengthOffset)), dbf.Length);
        return dbf;
    }

    private static byte ReadLanguageDriverId(string dbfPath)
    {
        using var dbf = File.OpenRead(dbfPath);
        if (dbf.Length <= LanguageDriverOffset)
        {
            return NoLanguageDriver;
        }

        dbf.Position = LanguageDriverOffset;
        return (byte)dbf.ReadByte();
    }
}

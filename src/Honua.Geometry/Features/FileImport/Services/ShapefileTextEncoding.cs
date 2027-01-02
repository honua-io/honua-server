// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;
using System.Text.Unicode;

namespace Honua.Core.Features.FileImport.Services;

// The .cpg file names the DBF text encoding; without one, the DBF language driver byte does. A declared
// encoding this server cannot read fails the import, because decoding with another one corrupts the text.
// With nothing declared, the DBF records are read as UTF-8 when valid, otherwise as Windows-1252, reported to the caller.
// A declared multibyte encoding, such as UTF-8, whose records hold invalid bytes is read as Windows-1252 and reported.
internal static class ShapefileTextEncoding
{
    private const int LanguageDriverOffset = 29;
    private const int HeaderLengthOffset = 8;
    private const int RecordCountOffset = 4;
    private const int RecordLengthOffset = 10;
    private const int DbfHeaderLength = 32;
    private const int DbfDescriptorLength = 32;
    private const int DbfFieldTypeOffset = 11;
    private const int DbfFieldLengthOffset = 16;
    private const byte DbfHeaderTerminator = 0x0D;
    private const int MaxQuotedCpgLength = 40;
    private const int MaxCpgBytes = 256;
    private const byte NoLanguageDriver = 0x00;
    private const string Windows1252Name = "windows-1252";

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
        if ((declared is null || !declared.IsSingleByte)
            && await TryResolveMultibyteAsync(dbfPath, declared, cancellationToken).ConfigureAwait(false) is { } resolved)
        {
            return resolved;
        }

        await using var records = await OpenRecordsAsync(dbfPath, cancellationToken).ConfigureAwait(false);
        if (records is null)
        {
            return new ImportTextEncodingChoice(declared ?? ImportTextEncodings.Utf8);
        }

        return declared is null
            ? await ImportTextEncodings.DetectUtf8OrWindows1252Async(records, cancellationToken).ConfigureAwait(false)
            : await ImportTextEncodings.ConfirmDeclaredAsync(records, declared, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ImportTextEncodingChoice?> TryResolveMultibyteAsync(
        string dbfPath,
        Encoding? declared,
        CancellationToken cancellationToken)
    {
        var targetEncoding = declared ?? ImportTextEncodings.Utf8;
        var validDbfEncoding = await TryValidateDbfEncodingAsync(dbfPath, targetEncoding, cancellationToken).ConfigureAwait(false);
        if (validDbfEncoding is null)
        {
            return null;
        }

        if (validDbfEncoding.Value)
        {
            return new ImportTextEncodingChoice(targetEncoding);
        }

        return declared is null
            ? new ImportTextEncodingChoice(ImportTextEncodings.Windows1252) { FallbackEncodingName = Windows1252Name }
            : new ImportTextEncodingChoice(ImportTextEncodings.Windows1252)
            {
                FallbackEncodingName = Windows1252Name,
                MismatchedDeclaredName = declared.WebName
            };
    }

    private readonly record struct DbfFieldSpan(int Offset, int Length);

    private readonly record struct DbfLayout(int HeaderLength, int RecordLength, int RecordCount)
    {
        public required List<DbfFieldSpan> CharacterFields { get; init; }
    }

    private static async Task<bool?> TryValidateDbfEncodingAsync(
        string dbfPath,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        await using var dbf = File.OpenRead(dbfPath);
        var layout = await ReadDbfLayoutAsync(dbf, cancellationToken).ConfigureAwait(false);
        if (layout is null)
        {
            return null;
        }

        dbf.Position = layout.Value.HeaderLength;
        var validator = new DbfEncodingValidator(encoding, layout.Value);
        return await validator.ValidateRecordsAsync(dbf, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DbfLayout?> ReadDbfLayoutAsync(FileStream dbf, CancellationToken cancellationToken)
    {
        var header = new byte[DbfHeaderLength];
        if (await dbf.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < header.Length)
        {
            return null;
        }

        var recordCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(RecordCountOffset));
        var headerLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(HeaderLengthOffset));
        var recordLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(RecordLengthOffset));
        if (recordCount > int.MaxValue || headerLength <= DbfHeaderLength || headerLength > dbf.Length || recordLength < 1)
        {
            return null;
        }

        var descriptors = new byte[headerLength - DbfHeaderLength];
        await dbf.ReadExactlyAsync(descriptors, cancellationToken).ConfigureAwait(false);
        var fields = ParseCharacterFields(descriptors, recordLength);
        return fields is null ? null : new DbfLayout(headerLength, recordLength, (int)recordCount) { CharacterFields = fields };
    }

    private static List<DbfFieldSpan>? ParseCharacterFields(ReadOnlySpan<byte> descriptors, int recordLength)
    {
        var fields = new List<DbfFieldSpan>();
        var offset = 1;
        for (var start = 0; start + DbfDescriptorLength <= descriptors.Length && descriptors[start] != DbfHeaderTerminator; start += DbfDescriptorLength)
        {
            var type = (char)descriptors[start + DbfFieldTypeOffset];
            var length = descriptors[start + DbfFieldLengthOffset];
            if (type == 'C' && length > 0)
            {
                fields.Add(new DbfFieldSpan(offset, length));
            }

            offset += length;
        }

        return offset == recordLength ? fields : null;
    }

    private sealed class DbfEncodingValidator
    {
        private const int TailBufferBytes = 4096;
        private const int MinCharBufferLength = 8;
        private readonly DbfLayout _layout;
        private readonly bool _isUtf8;
        private readonly Decoder? _strictDecoder;
        private readonly char[] _charBuffer;

        public DbfEncodingValidator(Encoding encoding, DbfLayout layout)
        {
            _layout = layout;
            _isUtf8 = encoding.CodePage == Encoding.UTF8.CodePage;
            if (_isUtf8)
            {
                _charBuffer = [];
                return;
            }

            var strict = ImportTextEncodings.StrictExceptionEncoding(encoding);
            _strictDecoder = strict.GetDecoder();
            _charBuffer = new char[Math.Max(strict.GetMaxCharCount(Math.Max(layout.RecordLength, TailBufferBytes)), MinCharBufferLength)];
        }

        public async Task<bool> ValidateRecordsAsync(FileStream dbf, CancellationToken cancellationToken)
        {
            var record = new byte[_layout.RecordLength];
            for (var i = 0; i < _layout.RecordCount; i++)
            {
                var read = await dbf.ReadAtLeastAsync(record, record.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                if (read < record.Length)
                {
                    return IsValidComplete(record.AsSpan(0, read));
                }

                if (!IsValidRecord(record))
                {
                    return false;
                }
            }

            return await IsValidTailAsync(dbf, cancellationToken).ConfigureAwait(false);
        }

        private bool IsValidComplete(ReadOnlySpan<byte> bytes)
            => _isUtf8
                ? Utf8.IsValid(bytes)
                : ImportTextEncodings.IsValidCompleteBytes(bytes, _strictDecoder!, _charBuffer);

        private bool IsValidField(ReadOnlySpan<byte> bytes)
            => _isUtf8
                ? ImportTextEncodings.ValidUtf8PrefixLength(bytes) is not null
                : ImportTextEncodings.IsValidFieldBytes(bytes, _strictDecoder!, _charBuffer);

        private bool IsValidRecord(ReadOnlySpan<byte> record)
        {
            var cursor = 0;
            foreach (var field in _layout.CharacterFields)
            {
                if (field.Offset > cursor && !IsValidComplete(record[cursor..field.Offset]))
                {
                    return false;
                }

                if (!IsValidField(record.Slice(field.Offset, field.Length)))
                {
                    return false;
                }

                cursor = field.Offset + field.Length;
            }

            return cursor >= record.Length || IsValidComplete(record[cursor..]);
        }

        private async Task<bool> IsValidTailAsync(FileStream dbf, CancellationToken cancellationToken)
        {
            var tail = new byte[TailBufferBytes];
            if (_isUtf8)
            {
                return await IsValidUtf8TailAsync(dbf, tail, cancellationToken).ConfigureAwait(false);
            }

            _strictDecoder!.Reset();
            try
            {
                int tailRead;
                while ((tailRead = await dbf.ReadAsync(tail, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    _strictDecoder.Convert(tail.AsSpan(0, tailRead), _charBuffer, flush: false, out _, out _, out _);
                }

                _strictDecoder.Convert([], _charBuffer, flush: true, out _, out _, out _);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static async Task<bool> IsValidUtf8TailAsync(FileStream dbf, byte[] tail, CancellationToken cancellationToken)
        {
            int tailRead;
            while ((tailRead = await dbf.ReadAsync(tail, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (!Utf8.IsValid(tail.AsSpan(0, tailRead)))
                {
                    return false;
                }
            }

            return true;
        }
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

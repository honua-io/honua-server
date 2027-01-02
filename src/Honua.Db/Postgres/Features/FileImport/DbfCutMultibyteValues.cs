// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Features.FileImport;

// Re-reads raw multibyte character fields that had a character cut at the DBF field width
// boundary so the incomplete trailing bytes are left out instead of decoded as replacement text.
internal sealed class DbfCutMultibyteValues : IDisposable
{
    private const int MinCharBufferLength = 8;
    private readonly FileStream? _dbf;
    private readonly DbfStructure _structure;
    private readonly IReadOnlyList<DbfStructure.DbfField> _fields;
    private readonly byte[] _buffer;
    private readonly bool _isUtf8;
    private readonly Decoder? _strictDecoder;
    private readonly char[] _charBuffer;

    public DbfCutMultibyteValues(string dbfPath, DbfStructure structure, Encoding encoding)
    {
        _structure = structure;
        _isUtf8 = encoding.CodePage == Encoding.UTF8.CodePage;
        _fields = !encoding.IsSingleByte
            ? [.. structure.Fields.Where(static field => field.Type == 'C' && field.Length > 0)]
            : [];
        _dbf = _fields.Count == 0 ? null : File.OpenRead(dbfPath);
        var maxFieldLength = _fields.Count == 0 ? 0 : _fields.Max(static field => field.Length);
        _buffer = maxFieldLength == 0 ? [] : new byte[maxFieldLength];
        if (maxFieldLength == 0 || _isUtf8)
        {
            _charBuffer = [];
            return;
        }

        var strict = ImportTextEncodings.StrictExceptionEncoding(encoding);
        _strictDecoder = strict.GetDecoder();
        _charBuffer = new char[Math.Max(strict.GetMaxCharCount(maxFieldLength), MinCharBufferLength)];
    }

    public void Apply(int recordIndex, IAttributesTable attributes)
    {
        if (_dbf is null)
        {
            return;
        }

        var header = _structure.Header;
        var recordOffset = header.HeaderLength + ((long)recordIndex * header.RecordLength);
        foreach (var field in _fields)
        {
            if (!attributes.Exists(field.Name))
            {
                continue;
            }

            _dbf.Position = recordOffset + field.Offset;
            var cell = _buffer.AsSpan(0, field.Length);
            _dbf.ReadExactly(cell);
            if (DecodeCutValue(cell) is { } trimmed)
            {
                attributes[field.Name] = trimmed;
            }
        }
    }

    private string? DecodeCutValue(ReadOnlySpan<byte> cell)
    {
        if (_isUtf8)
        {
            return ImportTextEncodings.ValidUtf8PrefixLength(cell) is { } validLength && validLength < cell.Length
                ? Encoding.UTF8.GetString(cell[..validLength]).TrimEnd(' ', '\0')
                : null;
        }

        return ImportTextEncodings.DecodeCutMultibyteField(cell, _strictDecoder!, _charBuffer);
    }

    public void Dispose() => _dbf?.Dispose();
}

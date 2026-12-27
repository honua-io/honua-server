// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Features.FileImport;

// Re-reads raw UTF-8 character fields that had a multibyte character cut at the DBF field width
// boundary so the incomplete trailing bytes are left out instead of decoded as U+FFFD.
internal sealed class DbfCutUtf8Values : IDisposable
{
    private readonly FileStream? _dbf;
    private readonly DbfStructure _structure;
    private readonly IReadOnlyList<DbfStructure.DbfField> _fields;
    private readonly byte[] _buffer;

    public DbfCutUtf8Values(string dbfPath, DbfStructure structure, Encoding encoding)
    {
        _structure = structure;
        _fields = encoding.CodePage == Encoding.UTF8.CodePage
            ? [.. structure.Fields.Where(static field => field.Type == 'C' && field.Length > 0)]
            : [];
        _dbf = _fields.Count == 0 ? null : File.OpenRead(dbfPath);
        _buffer = _fields.Count == 0 ? [] : new byte[_fields.Max(static field => field.Length)];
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
            if (ImportTextEncodings.ValidUtf8PrefixLength(cell) is { } validLength && validLength < cell.Length)
            {
                attributes[field.Name] = Encoding.UTF8.GetString(cell[..validLength]).TrimEnd(' ', '\0');
            }
        }
    }

    public void Dispose() => _dbf?.Dispose();
}

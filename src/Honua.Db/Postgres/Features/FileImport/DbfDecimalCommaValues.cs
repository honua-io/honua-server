// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Features.FileImport;

// Rereads the raw text of numeric fields that hold commas. The shapefile library parses with thousands
// separators allowed, so "1,50" would become 150. A single comma in a field with decimal places is a decimal
// comma, stored as the same number type the library chose for the field; any other comma makes the value
// unreadable, reported as a row failure rather than guessed.
internal sealed class DbfDecimalCommaValues : IDisposable
{
    private const int MaxQuotedValueLength = 40;

    private readonly FileStream? _dbf;
    private readonly DbfStructure _structure;
    private readonly IReadOnlyList<DbfStructure.DbfField> _fields;

    public DbfDecimalCommaValues(string dbfPath, DbfStructure structure, CancellationToken cancellationToken = default)
    {
        _structure = structure;
        _fields = structure.FieldsWithCommas(dbfPath, cancellationToken);
        _dbf = _fields.Count == 0 ? null : File.OpenRead(dbfPath);
    }

    // Replaces each comma value in the record's attributes; returns why the record cannot be read, or null.
    public string? Apply(int recordIndex, IAttributesTable attributes)
    {
        foreach (var field in _fields)
        {
            var text = ReadCell(recordIndex, field);
            if (!text.Contains(','))
            {
                continue;
            }

            var value = ParseDecimalComma(text, field);
            if (value is null)
            {
                return $"field '{field.Name}' holds '{ImportMessageText.Excerpt(text, MaxQuotedValueLength)}', which is not a number";
            }

            if (attributes.Exists(field.Name))
            {
                attributes[field.Name] = attributes[field.Name] is decimal ? value.Value : (double)value.Value;
            }
        }

        return null;
    }

    public void Dispose() => _dbf?.Dispose();

    private string ReadCell(int recordIndex, DbfStructure.DbfField field)
    {
        var header = _structure.Header;
        _dbf!.Position = header.HeaderLength + ((long)recordIndex * header.RecordLength) + field.Offset;
        var cell = new byte[field.Length];
        _dbf.ReadExactly(cell);
        return Encoding.ASCII.GetString(cell).Trim(' ', '*', '\0');
    }

    private static decimal? ParseDecimalComma(string text, DbfStructure.DbfField field)
    {
        var commaIndex = text.IndexOf(',', StringComparison.Ordinal);
        var isDecimalComma = field.DecimalCount > 0
            && commaIndex == text.LastIndexOf(',')
            && !text.Contains('.', StringComparison.Ordinal);
        return isDecimalComma
            && decimal.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
    }
}

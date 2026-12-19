// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Services;
using Honua.Infrastructure.Helpers;
using NetTopologySuite.IO.Esri.Dbf.Fields;

namespace Honua.Io.Export.Writers;

// Converts feature attributes to DBF values and counts what the DBF format cannot hold, so the
// export reports every lossy conversion instead of applying it silently.
internal sealed class ShapefileDbfRowWriter(ExportField[] fields, Dictionary<string, string> dbfFieldMap)
{
    internal const int MaxDbfTextBytes = 254;

    private readonly Dictionary<string, int> _truncatedTextRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _droppedTimeOfDayRows = new(StringComparer.Ordinal);

    public void SetValues(DbfFieldCollection writerFields, ImmutableDictionary<string, object?> attributes)
    {
        foreach (var field in fields)
        {
            if (!dbfFieldMap.TryGetValue(field.Name, out var dbfName) || writerFields[dbfName] is not { } dbfField)
            {
                continue;
            }

            attributes.TryGetValue(field.Name, out var value);
            dbfField.Value = value is null or DBNull ? null : ToDbfValue(field, value);
        }
    }

    public IEnumerable<string> LossWarnings()
    {
        foreach (var field in fields)
        {
            if (_truncatedTextRows.TryGetValue(field.Name, out var truncated))
            {
                yield return $"Field '{field.Name}': text in {RowCount(truncated)} cut to {MaxDbfTextBytes} bytes (Shapefile DBF text limit).";
            }

            if (_droppedTimeOfDayRows.TryGetValue(field.Name, out var dropped))
            {
                yield return $"Field '{field.Name}': time of day dropped from {RowCount(dropped)} (Shapefile DBF date fields store only the date).";
            }
        }
    }

    internal static string FitDbfText(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= MaxDbfTextBytes)
        {
            return text;
        }

        var bytes = 0;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > MaxDbfTextBytes)
            {
                break;
            }

            length += rune.Utf16SequenceLength;
        }

        return text[..length];
    }

    internal object? ToDbfValue(ExportField field, object value) => field.Type switch
    {
        ExportFieldType.Boolean when value is bool b => b,
        ExportFieldType.Boolean when value is string s && bool.TryParse(s, out var parsedBool) => parsedBool,
        ExportFieldType.Date or ExportFieldType.DateTime => ToDbfDate(field.Name, value),
        // An exact decimal arrives as canonical text; the DBF numeric column takes the double.
        ExportFieldType.Double when value is string text && ExactAttributeValues.ToFiniteDouble(text) is { } number => number,
        ExportFieldType.Binary when value is byte[] bytes => ToDbfText(field.Name, Convert.ToBase64String(bytes)),
        ExportFieldType.String
            or ExportFieldType.Time
            or ExportFieldType.Json
            or ExportFieldType.Binary
            or ExportFieldType.Uuid
            or ExportFieldType.Unknown => ToDbfText(field.Name, Convert.ToString(value, CultureInfo.InvariantCulture)),
        _ => value
    };

    private DateTime? ToDbfDate(string fieldName, object value)
    {
        if (StoredTemporalValues.ToUtcInstant(value) is not { } instant)
        {
            return null;
        }

        if (instant.TimeOfDay != TimeSpan.Zero)
        {
            Count(_droppedTimeOfDayRows, fieldName);
        }

        return instant.UtcDateTime;
    }

    private string? ToDbfText(string fieldName, string? text)
    {
        if (text is null)
        {
            return null;
        }

        var fitted = FitDbfText(OutputText.ForText(text));
        if (fitted.Length != text.Length)
        {
            Count(_truncatedTextRows, fieldName);
        }

        return fitted;
    }

    private static void Count(Dictionary<string, int> rows, string fieldName)
        => rows[fieldName] = rows.GetValueOrDefault(fieldName) + 1;

    private static string RowCount(int rows)
        => rows == 1 ? "1 row" : $"{rows.ToString(CultureInfo.InvariantCulture)} rows";
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.FileImport.Services;

// Spreadsheet exports mark missing numbers with tokens such as N/A. Those tokens do not decide a column's type:
// a typed column stores them as empty, and the import says how many there were.
internal sealed partial class ImportTypedColumnInference
{
    internal static readonly IReadOnlySet<string> MissingValueMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "NA", "N/A", "#N/A", "NULL", "NaN", "-", "--", "."
    };

    private readonly Dictionary<string, (int Count, string Example)> _missing = new(StringComparer.OrdinalIgnoreCase);

    private bool IsMissingValueMarker(object? value)
        => !preserveStringScalars && value is string text && MissingValueMarkers.Contains(text.Trim());

    private bool NoteMissingValue(string name, object? value)
    {
        if (!IsMissingValueMarker(value))
        {
            return false;
        }

        var (count, example) = _missing.GetValueOrDefault(name, (0, ((string)value!).Trim()));
        _missing[name] = (count + 1, example);
        return true;
    }

    private string? MissingValueWarning(string column)
        => _missing.TryGetValue(column, out var missing)
            ? string.Create(CultureInfo.InvariantCulture,
                $"Column '{column}': {missing.Count} value(s) such as '{missing.Example}' mark a missing value and were stored as empty (NULL).")
            : null;
}

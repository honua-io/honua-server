// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Import.FileImport;

namespace Honua.Import.RasterImport;

// A raster option the endpoint does not read is refused by name, so a misspelt field never falls back to the default silently.
internal sealed class RasterImportFields
{
    private static readonly FrozenSet<string> _known = new[]
        {
            "layerId", "name", "description", "srid", "acquisitionDate", "tileZoomLevels",
        }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private string? _repeated;

    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsKnownField(string name) => _known.Contains(name);

    public bool ContainsField(string name) => Values.ContainsKey(name);

    public void Add(string name, string value)
    {
        if (!Values.TryAdd(name, value))
        {
            _repeated ??= name;
        }
    }

    public string? FindProblem()
    {
        if (_repeated is not null)
        {
            return ImportRequestFields.RepeatedFieldMessage(_repeated);
        }

        var unknown = Values.Keys.Where(static name => !_known.Contains(name)).Order(StringComparer.Ordinal).FirstOrDefault();
        if (unknown is not null)
        {
            return ImportRequestFields.UnknownFieldMessage(unknown);
        }

        return Values.GetValueOrDefault("srid") is { } srid && !IsWholeNumber(srid.Trim())
            ? "Field 'srid' must be an integer."
            : null;
    }

    private static bool IsWholeNumber(string text) => text.Length is > 0 and <= 9 && text.All(char.IsAsciiDigit);
}

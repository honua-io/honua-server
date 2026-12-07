// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.FeatureExport;

// A date or timestamp outside the range a format can carry (infinity, year 10000, BC) is written as the
// database's text, which a strict reader may read as empty. The export counts them per field and logs one line.
internal sealed partial class OutOfRangeTemporalValues
{
    private readonly Dictionary<string, int> _countsByField = new(StringComparer.Ordinal);

    public void Record(string fieldName) => CollectionsMarshal.GetValueRefOrAddDefault(_countsByField, fieldName, out _)++;

    public string Describe()
        => string.Join(", ", _countsByField
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key} ({entry.Value.ToString(CultureInfo.InvariantCulture)})"));

    public void LogIfAny(ILogger logger, string format)
    {
        if (_countsByField.Count > 0)
        {
            WroteAsText(logger, format, Describe());
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Format} export wrote dates outside the format's range as database text; field (count): {Fields}")]
    private static partial void WroteAsText(ILogger logger, string format, string fields);
}

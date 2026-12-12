// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Protocols.Stac;

// limit and offset bind as text so a non-integer value reaches the handler and gets a problem body instead of an empty binding 400.
internal sealed record StacPagingParameters(int? Limit, int? Offset, string? Error)
{
    internal static StacPagingParameters Parse(string? limitText, string? offsetText)
    {
        var limit = ParseInteger(limitText, "limit");
        var offset = ParseInteger(offsetText, "offset");
        var error = limit.Error ?? offset.Error
            ?? (offset.Value < 0 ? "offset must be greater than or equal to 0." : null);
        return new StacPagingParameters(limit.Value, offset.Value, error);
    }

    private static (int? Value, string? Error) ParseInteger(string? text, string name)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (null, null);
        }

        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? (parsed, null)
            : (null, $"{name} must be a valid integer.");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Protocols.Stac;

// limit and offset bind as text so a non-integer value reaches the handler and gets a problem body instead of an empty binding 400.
internal static class StacPagingParameters
{
    internal static bool TryParse(string? limitText, string? offsetText, out int? limit, out int? offset, out string? error)
    {
        offset = null;
        if (!TryParseInteger(limitText, "limit", out limit, out error)
            || !TryParseInteger(offsetText, "offset", out offset, out error))
        {
            return false;
        }

        if (offset is < 0)
        {
            error = "offset must be greater than or equal to 0.";
            return false;
        }

        return true;
    }

    private static bool TryParseInteger(string? text, string name, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }

        error = $"{name} must be a valid integer.";
        return false;
    }
}

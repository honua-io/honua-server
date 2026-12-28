// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class AttachmentEndpoints
{
    private static bool TryParseObjectIds(
        Dictionary<string, StringValues> values,
        out long[] objectIds,
        out string? error)
    {
        objectIds = [];
        error = null;

        if (!TryGetObjectIdValues(values, out var rawValues))
        {
            error = "objectIds parameter is required";
            return false;
        }

        var tokens = new List<string>();
        foreach (var raw in rawValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var segments = raw.Split(',', StringSplitOptions.TrimEntries);
            foreach (var segment in segments)
            {
                if (segment.Length == 0)
                {
                    error = "objectIds parameter must contain only numeric values";
                    return false;
                }

                tokens.Add(segment);
            }
        }

        if (tokens.Count == 0)
        {
            error = "objectIds parameter is required";
            return false;
        }

        var parsed = new List<long>(tokens.Count);
        foreach (var token in tokens)
        {
            if (!long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId))
            {
                error = "objectIds parameter must contain only numeric values";
                return false;
            }

            parsed.Add(objectId);
        }

        objectIds = parsed.Distinct().ToArray();
        return true;
    }

    private static bool TryParseReturnUrl(
        Dictionary<string, StringValues> values,
        out bool returnUrl,
        out string? error)
    {
        returnUrl = false;
        error = null;

        if (!values.TryGetValue("returnUrl", out var raw) &&
            !values.TryGetValue("returnurl", out raw))
        {
            return true;
        }

        var value = raw.ToString();
        if (bool.TryParse(value, out var parsedBool))
        {
            returnUrl = parsedBool;
            return true;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt))
        {
            returnUrl = parsedInt != 0;
            return true;
        }

        error = "returnUrl must be a boolean value";
        return false;
    }

    private static bool TryParseAttachmentFilter(
        Dictionary<string, StringValues> values,
        out AttachmentQueryFilter filter,
        out string? error)
    {
        filter = AttachmentQueryFilter.None;
        error = null;

        var attachmentTypes = SplitCsv(GetFirst(values, "attachmentTypes", "attachmenttypes"));
        var keywords = SplitCsv(GetFirst(values, "keywords"));

        long? minSize = null;
        long? maxSize = null;
        var sizeRaw = GetFirst(values, "size");
        if (!string.IsNullOrWhiteSpace(sizeRaw))
        {
            var parts = sizeRaw.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 2)
            {
                error = "size must be a single value or an inclusive 'lower,upper' byte range";
                return false;
            }

            if (!TryParseOptionalSize(parts[0], out minSize, out error))
            {
                return false;
            }

            if (parts.Length == 2 && !TryParseOptionalSize(parts[1], out maxSize, out error))
            {
                return false;
            }

            if (minSize.HasValue && maxSize.HasValue && minSize.Value > maxSize.Value)
            {
                error = "size lower bound must not exceed the upper bound";
                return false;
            }
        }

        filter = new AttachmentQueryFilter
        {
            AttachmentTypes = [.. attachmentTypes],
            Keywords = [.. keywords],
            MinSize = minSize,
            MaxSize = maxSize
        };

        return true;
    }

    private static bool TryParseOptionalSize(string raw, out long? size, out string? error)
    {
        size = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            error = "size bounds must be non-negative integers (bytes)";
            return false;
        }

        size = parsed;
        return true;
    }

    private static List<string> SplitCsv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return [.. raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private static string? GetFirst(Dictionary<string, StringValues> values, params string[] keys)
    {
        var keyIndex = 0;
        while (keyIndex < keys.Length)
        {
            if (values.TryGetValue(keys[keyIndex], out var raw) &&
                !StringValues.IsNullOrEmpty(raw))
            {
                return raw.ToString();
            }

            keyIndex++;
        }

        return null;
    }

    private static bool TryGetObjectIdValues(
        Dictionary<string, StringValues> values,
        out StringValues rawValues)
    {
        if (values.TryGetValue("objectIds", out rawValues) ||
            values.TryGetValue("objectids", out rawValues))
        {
            return true;
        }

        if (values.TryGetValue("objectId", out rawValues) ||
            values.TryGetValue("objectid", out rawValues))
        {
            return true;
        }

        rawValues = default;
        return false;
    }

    private static long? TryGetRouteLongValue(HttpContext context, string key, out string? error)
    {
        error = null;

        if (!context.Request.RouteValues.TryGetValue(key, out var value) || value == null)
        {
            return null;
        }

        if (long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        error = $"{key} route parameter must be a valid long integer";
        return null;
    }
}

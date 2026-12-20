// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Protocols.Scene;

internal enum SceneByteRangeOutcome
{
    // Malformed, another unit, or several ranges: RFC 9110 lets a server ignore the header and send everything.
    NotApplicable,
    Unsatisfiable,
    Satisfiable
}

internal static class SceneByteRangeParser
{
    public static SceneByteRangeOutcome Parse(string headerValue, long totalSize, out SceneByteRange range)
    {
        range = default;
        if (!RangeHeaderValue.TryParse(headerValue, out var parsed)
            || !string.Equals(parsed.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            || parsed.Ranges.Count != 1)
        {
            return SceneByteRangeOutcome.NotApplicable;
        }

        var requested = parsed.Ranges.First();
        var (start, end) = requested.From is { } from
            ? (from, Math.Min(requested.To ?? long.MaxValue, totalSize - 1))
            : (Math.Max(0, totalSize - requested.To!.Value), totalSize - 1);
        if (start > end)
        {
            return SceneByteRangeOutcome.Unsatisfiable;
        }

        range = new SceneByteRange(start, end - start + 1);
        return SceneByteRangeOutcome.Satisfiable;
    }
}

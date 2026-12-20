// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;

namespace Honua.Infrastructure.Caching;

// Start and End are inclusive and lie inside the representation; they are meaningful only when Outcome is Satisfiable.
internal readonly record struct RequestedByteRange(ByteRangeOutcome Outcome, long Start, long End)
{
    internal static readonly RequestedByteRange NotApplicable = new(ByteRangeOutcome.NotApplicable, 0, 0);

    private static readonly RequestedByteRange Unsatisfiable = new(ByteRangeOutcome.Unsatisfiable, 0, 0);

    internal long Length => End - Start + 1;

    internal static RequestedByteRange Parse(string headerValue, long totalSize)
    {
        if (!RangeHeaderValue.TryParse(headerValue, out var parsed)
            || !string.Equals(parsed.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            || parsed.Ranges.Count != 1)
        {
            return NotApplicable;
        }

        var requested = parsed.Ranges.First();
        var (start, end) = requested.From is { } from
            ? (from, Math.Min(requested.To ?? long.MaxValue, totalSize - 1))
            : (Math.Max(0, totalSize - requested.To!.Value), totalSize - 1);
        return start <= end ? new RequestedByteRange(ByteRangeOutcome.Satisfiable, start, end) : Unsatisfiable;
    }
}

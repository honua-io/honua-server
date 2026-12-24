// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Server.Features.Admin.LayerUsage;

// Sampled values come from the request, so each is cut to a length worth storing, and characters
// that PostgreSQL text or a log line cannot carry are removed.
internal static class LayerUsageText
{
    internal const int MaxLength = 256;

    // The totals count every layer of every stored request, so this bounds that query's cost.
    internal const int MaxLayersPerRequest = 20;

    public static string Bound(string value)
    {
        var bounded = new StringBuilder(Math.Min(value.Length, MaxLength));
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
            {
                continue;
            }

            if (bounded.Length + rune.Utf16SequenceLength > MaxLength)
            {
                break;
            }

            bounded.Append(rune);
        }

        return bounded.ToString();
    }

    public static string? BoundOrNull(string? value)
        => value is not null && Bound(value) is { Length: > 0 } bounded ? bounded : null;

    public static string[] BoundLayerIds(IReadOnlyList<string> layerIds)
        => [.. layerIds
            .Select(Bound)
            .Where(static layerId => !string.IsNullOrWhiteSpace(layerId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxLayersPerRequest)];
}

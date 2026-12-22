// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Scene.Assets;

internal enum SceneContentPathMode
{
    ArchiveImport,
    StrictEncodedSegments,
}

internal readonly record struct SceneContentPathRequest
{
    public required string BaseDirectory { get; init; }

    public required string Uri { get; init; }

    public required SceneContentPathMode Mode { get; init; }
}

internal static class SceneContentPath
{
    public static string? NormalizeRelativePath(SceneContentPathRequest request)
    {
        var pathEnd = request.Uri.IndexOfAny(['?', '#']);
        var rawPath = pathEnd >= 0 ? request.Uri[..pathEnd] : request.Uri;
        var candidate = request.Mode == SceneContentPathMode.ArchiveImport
            ? Uri.UnescapeDataString(rawPath)
            : rawPath;

        if (!IsSafePathPrefix(candidate, request.Mode))
        {
            return null;
        }

        var segments = new List<string>(request.BaseDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var rawSegment in candidate.Split('/'))
        {
            if (!TryAppendSegment(segments, rawSegment, request.Mode))
            {
                return null;
            }
        }

        if (request.Mode == SceneContentPathMode.StrictEncodedSegments && segments.Count == 0)
        {
            return null;
        }

        return string.Join('/', segments);
    }

    private static bool IsSafePathPrefix(string candidate, SceneContentPathMode mode)
    {
        if (candidate.Length == 0
            || candidate.StartsWith('/')
            || candidate.Contains('\\', StringComparison.Ordinal)
            || candidate.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        return mode != SceneContentPathMode.StrictEncodedSegments
            || !candidate.Contains('\0', StringComparison.Ordinal);
    }

    private static bool TryAppendSegment(List<string> segments, string rawSegment, SceneContentPathMode mode)
    {
        if (rawSegment.Length == 0 || rawSegment == ".")
        {
            return true;
        }

        if (rawSegment == "..")
        {
            if (segments.Count == 0)
            {
                return false;
            }

            segments.RemoveAt(segments.Count - 1);
            return true;
        }

        var segment = mode == SceneContentPathMode.StrictEncodedSegments
            ? DecodeStrictSegment(rawSegment)
            : rawSegment;
        if (segment is null)
        {
            return false;
        }

        segments.Add(segment);
        return true;
    }

    private static string? DecodeStrictSegment(string rawSegment)
    {
        // Decode once and reject separators, dot traversal, schemes, NUL, or double-encoding.
        var value = Uri.UnescapeDataString(rawSegment);
        if (value is "." or ".."
            || value.Contains('/', StringComparison.Ordinal)
            || value.Contains('\\', StringComparison.Ordinal)
            || value.Contains(':', StringComparison.Ordinal)
            || value.Contains('\0', StringComparison.Ordinal)
            || value.Contains("%2e", StringComparison.OrdinalIgnoreCase)
            || value.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || value.Contains("%5c", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value;
    }
}

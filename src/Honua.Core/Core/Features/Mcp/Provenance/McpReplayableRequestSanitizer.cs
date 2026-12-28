// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Core.Features.Mcp.Provenance;

public sealed record McpReplayableRequestInput
{
    public required string Protocol { get; init; }

    public required string Method { get; init; }

    public required string Path { get; init; }

    public IEnumerable<KeyValuePair<string, string?>>? QueryParameters { get; init; }

    public string? RawQueryString { get; init; }

    public string? BodySha256 { get; init; }

    public required string ResponseSha256 { get; init; }
}

public static class McpReplayableRequestSanitizer
{
    public const int MaxCanonicalQueryLength = 4096;

    public static readonly IReadOnlySet<string> AllowedProtocols = new HashSet<string>(StringComparer.Ordinal)
    {
        "geoservices-rest",
        "ogc-api-features",
        "ogc-api-tiles",
        "ogc-api-coverages",
        "ogc-api-edr",
        "ogc-api-processes",
        "wfs",
        "wms",
        "wcs",
        "wmts",
        "odata",
        "stac",
        "sensorthings",
        "grpc",
    };

    public static readonly IReadOnlySet<string> AllowedMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "GET",
        "POST",
        "HEAD",
        "RPC",
    };

    public static readonly IReadOnlySet<string> ForbiddenSecretKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "authorization",
        "cookie",
        "x-api-key",
        "api_key",
        "apikey",
        "token",
        "access_token",
        "secret",
        "password",
        "client_secret",
        "x-honua-token",
        "x-honua-embed-key",
    };

    public static bool IsForbiddenSecretKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return false;
        }

        var trimmed = rawKey.Trim();
        if (MatchesForbiddenSecretKey(trimmed))
        {
            return true;
        }

        var decoded = SafeUnescape(trimmed).Trim();
        return MatchesForbiddenSecretKey(decoded);
    }

    private static bool MatchesForbiddenSecretKey(string candidate) =>
        ForbiddenSecretKeys.Contains(candidate)
        || candidate.EndsWith("-authorization", StringComparison.OrdinalIgnoreCase)
        || candidate.EndsWith("_authorization", StringComparison.OrdinalIgnoreCase);

    public static string SanitizePath(string rawPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawPath);
        var trimmed = rawPath.Trim();
        if (!trimmed.StartsWith('/') || trimmed.Contains("://", StringComparison.Ordinal))
        {
            throw new ArgumentException("Replayable request path must be an absolute path without scheme or host.", nameof(rawPath));
        }

        var cutIndex = trimmed.IndexOfAny(['?', '#']);
        var pathOnly = cutIndex >= 0 ? trimmed[..cutIndex] : trimmed;
        if (pathOnly.Length == 0 || pathOnly.Contains('@') || ContainsWhitespaceOrControl(pathOnly))
        {
            throw new ArgumentException("Replayable request path contains disallowed characters.", nameof(rawPath));
        }

        return pathOnly;
    }

    public static string? CanonicalizeQuery(IEnumerable<KeyValuePair<string, string?>>? parameters)
    {
        if (parameters is null)
        {
            return null;
        }

        var safePairs = new List<(string Key, string Value)>();
        foreach (var pair in parameters)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || IsForbiddenSecretKey(pair.Key))
            {
                continue;
            }

            safePairs.Add((pair.Key.Trim(), pair.Value ?? string.Empty));
        }

        return FormatSortedPairs(safePairs);
    }

    public static string? CanonicalizeRawQuery(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return null;
        }

        var trimmed = rawQuery.Trim();
        if (trimmed.StartsWith('?'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length == 0)
        {
            return null;
        }

        var safePairs = new List<(string Key, string Value)>();
        foreach (var segment in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = segment.IndexOf('=');
            var rawKey = eq >= 0 ? segment[..eq] : segment;
            var rawValue = eq >= 0 ? segment[(eq + 1)..] : string.Empty;
            var decodedKey = SafeUnescape(rawKey.Replace('+', ' ')).Trim();
            if (decodedKey.Length == 0 || IsForbiddenSecretKey(decodedKey) || IsForbiddenSecretKey(rawKey))
            {
                continue;
            }

            var decodedValue = SafeUnescape(rawValue.Replace('+', ' '));
            safePairs.Add((decodedKey, decodedValue));
        }

        return FormatSortedPairs(safePairs);
    }

    public static McpReplayableRequest CreateRequest(McpReplayableRequestInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!AllowedProtocols.Contains(input.Protocol))
        {
            throw new ArgumentException($"Unsupported provenance protocol '{input.Protocol}'.", nameof(input));
        }

        var normalizedMethod = input.Method.Trim().ToUpperInvariant();
        if (!AllowedMethods.Contains(normalizedMethod))
        {
            throw new ArgumentException($"Unsupported provenance method '{input.Method}'.", nameof(input));
        }

        var sanitizedPath = SanitizePath(input.Path);
        var query = input.QueryParameters is not null
            ? CanonicalizeQuery(input.QueryParameters)
            : CanonicalizeRawQuery(input.RawQueryString);

        return new McpReplayableRequest
        {
            Protocol = input.Protocol,
            Method = normalizedMethod,
            Path = sanitizedPath,
            QueryCanonical = query,
            BodySha256 = input.BodySha256,
            ResponseSha256 = input.ResponseSha256,
        };
    }

    private static string? FormatSortedPairs(List<(string Key, string Value)> pairs)
    {
        if (pairs.Count == 0)
        {
            return null;
        }

        pairs.Sort(static (left, right) =>
        {
            var keyCmp = string.CompareOrdinal(left.Key, right.Key);
            return keyCmp != 0 ? keyCmp : string.CompareOrdinal(left.Value, right.Value);
        });

        var builder = new StringBuilder();
        for (var i = 0; i < pairs.Count; i++)
        {
            var encodedPair = Uri.EscapeDataString(pairs[i].Key) + "=" + Uri.EscapeDataString(pairs[i].Value);
            var separatorLength = builder.Length > 0 ? 1 : 0;
            if (builder.Length + separatorLength + encodedPair.Length > MaxCanonicalQueryLength)
            {
                break;
            }

            if (separatorLength > 0)
            {
                builder.Append('&');
            }

            builder.Append(encodedPair);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static bool ContainsWhitespaceOrControl(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]) || char.IsControl(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static string SafeUnescape(string value)
    {
        var current = value;
        for (var round = 0; round < 2; round++)
        {
            string next;
            try
            {
                next = Uri.UnescapeDataString(current);
            }
            catch (UriFormatException)
            {
                return current;
            }

            if (string.Equals(next, current, StringComparison.Ordinal))
            {
                return current;
            }

            current = next;
        }

        return current;
    }
}

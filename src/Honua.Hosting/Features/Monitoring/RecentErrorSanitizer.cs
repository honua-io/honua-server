// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;

namespace Honua.Infrastructure.Monitoring;

internal static partial class RecentErrorSanitizer
{
    private const int MaxMessageLength = 240;

    [GeneratedRegex(
        "\\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\\.[A-Z]{2,}\\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(
        "\\b(password|pwd|secret|token|api[-_]?key|access[-_]?key|client[-_]?secret)\\b\\s*([:=])\\s*([^;\\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex KeyValuePattern();

    [GeneratedRegex(
        "\\bauthorization\\b\\s*([:=])\\s*(?:(?:bearer|basic|token|digest|negotiate|apikey)\\s+)?([^;,\\r\\n\\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex AuthorizationPattern();

    [GeneratedRegex(
        "\\b(bearer|basic)\\s+[A-Za-z0-9\\-._~+/]+=*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex AuthSchemeTokenPattern();

    public static string Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Unspecified error";
        }

        var sanitized = message.Trim();
        if (sanitized.Length > MaxMessageLength)
        {
            sanitized = sanitized[..MaxMessageLength] + "...";
        }

        sanitized = EmailPattern().Replace(sanitized, "***");
        sanitized = KeyValuePattern().Replace(sanitized, "$1$2***");
        sanitized = AuthorizationPattern().Replace(sanitized, "Authorization$1***");
        sanitized = AuthSchemeTokenPattern().Replace(sanitized, "$1 ***");

        return sanitized;
    }
}

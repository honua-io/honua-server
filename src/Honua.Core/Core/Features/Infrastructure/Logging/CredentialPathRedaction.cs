// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;

namespace Honua.Core.Features.Infrastructure.Logging;

public static partial class CredentialPathRedaction
{
    public const string Redacted = "[REDACTED]";

    public static string Redact(string? value)
        => string.IsNullOrEmpty(value) ? value ?? string.Empty : CredentialRoute().Replace(value, "$1" + Redacted);

    // Linear-time pattern: a regex timeout here could only be met by redacting the whole value.
    [GeneratedRegex(
        @"((?:/api/v[0-9]+(?:\.[0-9]+)?/(?:console/share/(?:link|embed)|attachments/downloads)|/wps/conformance/results)/)[^/?#\s]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CredentialRoute();
}

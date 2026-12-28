// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.RegularExpressions;

namespace Honua.Core.Features.Infrastructure.Logging;

// Cloud provider error bodies can echo request headers, SAS signatures or tokens back to the caller,
// and they flow into exception messages that end up in logs, so they are scrubbed and bounded first.
public static partial class ProviderErrorBodyRedactor
{
    public const int DefaultMaxLength = 512;

    private const string Ellipsis = "…";

    public static string Redact(string? body, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrEmpty(body) || maxLength <= 0)
        {
            return string.Empty;
        }

        // Bound the regex input first: scanning a multi-megabyte HTML error page costs time for nothing
        // that is logged. The slack keeps a value cut at the limit redactable.
        var scanLimit = (long)maxLength * 4L;
        var truncated = body.Length > scanLimit;
        var bounded = truncated ? body[..(int)scanLimit] : body;

        var redacted = AuthorizationRegex().Replace(bounded, CredentialPathRedaction.Redacted);
        redacted = JwtRegex().Replace(redacted, CredentialPathRedaction.Redacted);
        redacted = RedactCredentialValues(redacted);
        redacted = UriUserInfoRegex().Replace(redacted, "$1" + CredentialPathRedaction.Redacted + "@");

        var sanitized = LogValueRedactor.SanitizeForLog(redacted, maxLength);
        return truncated || redacted.Length > maxLength ? sanitized + Ellipsis : sanitized;
    }

    // A key such as ExpiredTokenException names an error, not a credential. The search resumes right after
    // that key, so a credential written after it, quoted or not, is still found.
    private static string RedactCredentialValues(string text)
    {
        var redacted = new StringBuilder(text.Length);
        var copied = 0;
        var match = CredentialValueRegex().Match(text);
        while (match.Success)
        {
            var key = match.Groups["key"];
            if (key.Value.EndsWith("exception", StringComparison.OrdinalIgnoreCase))
            {
                match = CredentialValueRegex().Match(text, key.Index + key.Length);
                continue;
            }

            var assignment = match.Groups["assignment"];
            redacted.Append(text, copied, assignment.Index + assignment.Length - copied).Append(CredentialPathRedaction.Redacted);
            copied = match.Index + match.Length;
            match = CredentialValueRegex().Match(text, copied);
        }

        return redacted.Append(text, copied, text.Length - copied).ToString();
    }

    // Linear-time patterns: a regex timeout here could only be met by redacting the whole body, and a
    // stalled thread, not the input, would decide when that happens.
    [GeneratedRegex(
        @"\b(?:Bearer|Basic|SharedKey(?:Lite)?)\s+[^\s""'<>,]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AuthorizationRegex();

    [GeneratedRegex(
        @"\b(?<assignment>(?<key>[\w-]*(?:password|passwd|secret|token|api[_-]?key|access[_-]?key|account[_-]?key|credential|signature)[\w-]*|pwd|sig)[""']?\s*[=:]\s*)(?:""(?:\\.|[^""\\])*(?:""|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s,;&""'<>}]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CredentialValueRegex();

    [GeneratedRegex(
        @"\beyJ[\w-]{8,}\.[\w-]+\.[\w-]*",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(
        @"([a-zA-Z][a-zA-Z0-9+.\-]*://)[^/\s@]+@",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UriUserInfoRegex();
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Operations;

// An approved change runs after its caller has left, so the proposal and the approval continuation are the only place
// where the caller learns what the admin API answered.
internal static partial class AdminApiFailureReason
{
    private const int MaxDetailLength = 500;

    internal static string Describe(OperationPolicyContext context, string statusLine, string payload)
        => !string.IsNullOrWhiteSpace(context.ApprovedProposalId) && ReadDetail(payload) is { Length: > 0 } detail
            ? $"{statusLine}: {detail}"
            : $"{statusLine}.";

    internal static string? ReadRawDetail(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("detail", out var detail) &&
                detail.ValueKind == JsonValueKind.String
                    ? detail.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadDetail(string payload)
        => ReadRawDetail(payload) is { } detail && DiagnosticTextRedactor.ScrubText(detail) is var scrubbed && IsPlainSentence(scrubbed)
            ? ErrorMessageSanitizer.Sanitize(scrubbed, fallback: string.Empty, MaxDetailLength)
            : string.Empty;

    private static bool IsPlainSentence(string text)
    {
        try
        {
            return PlainSentence().IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    // Admin API details are sentences of words, numbers, ids and single-quoted names. Addresses, paths, connection
    // settings and most database messages need other characters. The lookahead refuses the SQL, table names, ports and
    // credential values that can be written with these. It knows shapes only: a short secret, a bare host name or a
    // database message in plain words passes.
    [GeneratedRegex(
        """
        \A
        (?! .* (?: \d: | \bselect\b.*\bfrom\b | \bdelete\s+from\b | \binsert\s+into\b | \bupdate\b.*\bset\b
                | \btable\s+\p{L} | \bport\s+\d
                | \b(?:key|token|secret|credential|password)s?\b
                  (?: :?(?:\s+\p{L}+){0,2}:?\s*(?<!\p{L})' | \s+[\p{L}\d-]{12,} ) ) )
        (?: \(?
            (?> [0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}
              | \p{L}[\p{L}'’-]{0,39}\d{0,3}
              | '[\p{L}\p{N}\ _-]{1,128}'
              | \d{1,12}(?:\.\d{1,6})?%? )
            (?:\(s\))? \)? [.,;:!?]* (?: \ + | \z )
        )+ \z
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, 100)]
    private static partial Regex PlainSentence();
}

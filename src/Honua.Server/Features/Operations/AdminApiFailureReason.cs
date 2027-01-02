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
    private const int MaxShownLength = 500;

    internal static string Describe(OperationPolicyContext context, string statusLine, string payload)
        => !string.IsNullOrWhiteSpace(context.ApprovedProposalId) && ReadShownText(payload) is { Length: > 0 } text
            ? $"{statusLine}: {text}"
            : $"{statusLine}.";

    // The admin API refuses with problem details, or with a response envelope whose text is its message.
    internal static string? ReadRefusalText(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var answer = document.RootElement;
            return answer.ValueKind != JsonValueKind.Object
                ? null
                : ReadText(answer, "detail") ?? (IsFailureEnvelope(answer) ? ReadText(answer, "message") : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsFailureEnvelope(JsonElement answer)
        => answer.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False;

    private static string? ReadText(JsonElement answer, string property)
        => answer.TryGetProperty(property, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    private static string ReadShownText(string payload)
        => ReadRefusalText(payload) is { Length: <= MaxShownLength } text
            && DiagnosticTextRedactor.ScrubText(text) is { Length: <= MaxShownLength } scrubbed
            && PlainSentence().IsMatch(scrubbed)
            && !UnsafeShape().IsMatch(scrubbed)
                ? ErrorMessageSanitizer.Sanitize(scrubbed, fallback: string.Empty, MaxShownLength)
                : string.Empty;

    // Linear-time patterns: a regex timeout here could only be met by dropping the reason, and a stalled thread, not the
    // text, would decide when that happens.
    //
    // Admin API refusals are sentences of words, numbers, ids and single-quoted names, and may name a table with its schema.
    // Addresses, paths, connection settings and most database messages need other characters.
    [GeneratedRegex(
        """
        \A
        (?: \(?
            (?: [0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}
              | \p{L}[\p{L}'’-]{0,39}\d{0,3}
              | '[\p{L}\p{N}\ _*-]{1,128}'
              | table\ '[\p{L}\p{N}_]{1,63}\.[\p{L}\p{N}\ _-]{1,63}'
              | \d{1,12}(?:\.\d{1,6})?%? )
            (?:\(s\))? \)? [.,;:!?]* (?: \ + | \z )
        )+ \z
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking)]
    private static partial Regex PlainSentence();

    // The SQL, ports, credential values and runtime argument texts that can be written as a plain sentence. This knows
    // shapes only: a short secret, a bare host name or a database message in plain words passes.
    [GeneratedRegex(
        """
        \d: | \bselect\b.*\bfrom\b | \bdelete\s+from\b | \binsert\s+into\b | \bupdate\b.*\bset\b
        | \b(?:for|create|alter|drop|truncate)\s+table\b | \bport\s+\d
        | \bvalue\s+cannot\s+be\s+(?:null|an\s+empty|the\s+empty)\b
        | \bwas\s+out\s+of\s+(?:the\s+)?range\b | \bdoes\s+not\s+fall\s+within\s+the\s+expected\s+range\b
        | \b(?:key|token|secret|credential|password)s?\b
          (?: :?(?:\s+\p{L}+){0,2}(?::\s*|\s+)' | \s+[\p{L}\d-]{12,} )
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking)]
    private static partial Regex UnsafeShape();
}

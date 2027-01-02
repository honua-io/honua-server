// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;

namespace Honua.Core.Features.Infrastructure.Logging;

public static partial class DiagnosticTextRedactor
{
    public const string Redacted = CredentialPathRedaction.Redacted;

    public static Exception RedactException(Exception exception)
        => RedactException(exception, IsCredentialName);

    public static Exception RedactException(Exception exception, Func<string, bool> isCredentialName)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(isCredentialName);

        var rendered = exception.ToString();
        var scrubbedRendered = ScrubText(rendered, isCredentialName);
        if (string.Equals(scrubbedRendered, rendered, StringComparison.Ordinal))
        {
            return exception;
        }

        var scrubbedMessage = ScrubText(exception.Message, isCredentialName);
        var scrubbedStackTrace = exception.StackTrace is null ? null : ScrubText(exception.StackTrace, isCredentialName);
        return new RedactedException(scrubbedMessage, scrubbedStackTrace, scrubbedRendered);
    }

    public static string ScrubText(string text)
        => ScrubText(text, IsCredentialName);

    public static string ScrubText(string text, Func<string, bool> isCredentialName)
    {
        ArgumentNullException.ThrowIfNull(isCredentialName);

        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var scrubbed = CredentialPathRedaction.Redact(text);
        scrubbed = QueryParameter().Replace(scrubbed, match =>
            isCredentialName(Uri.UnescapeDataString(match.Groups[2].Value))
                ? string.Concat(match.Groups[1].Value, match.Groups[2].Value, "=", Redacted)
                : match.Value);
        scrubbed = AuthorizationScheme().Replace(scrubbed, "$1 " + Redacted);
        scrubbed = RawJwt().Replace(scrubbed, Redacted);
        scrubbed = ConnectionStringSecret().Replace(scrubbed, "$1" + Redacted);
        return UriUserInfo().Replace(scrubbed, "$1" + Redacted + "@");
    }

    public static bool IsCredentialName(string name) =>
        name.Equals("capability", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("key", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("signature", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("sig", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("pwd", StringComparison.OrdinalIgnoreCase);

    // Linear-time patterns: a regex timeout here could only be met by redacting the whole text, and a stalled thread,
    // not the input, would decide when that happens.
    [GeneratedRegex(@"([?&])([^?&=\s]+)=([^&\s]*)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex QueryParameter();

    [GeneratedRegex(@"\b(Bearer|Basic|SharedKey(?:Lite)?)\s+([A-Za-z0-9\-._~+/=:]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AuthorizationScheme();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(?:\.[A-Za-z0-9_-]*){0,2}\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex RawJwt();

    [GeneratedRegex(@"((?:^|[;,\s'""(])(?:Password|Pwd|Passphrase|AccountKey|SharedAccessKey|ClientSecret)\s*=\s*)(?:""[^""]*""|'[^']*'|[^;,\s'"")]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ConnectionStringSecret();

    [GeneratedRegex(@"([a-zA-Z][a-zA-Z0-9+.\-]*://)[^/\s@]+@", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UriUserInfo();

    private sealed class RedactedException(string message, string? stackTrace, string rendered)
        : Exception(message)
    {
        public override string? StackTrace => stackTrace;

        public override string ToString() => rendered;
    }
}

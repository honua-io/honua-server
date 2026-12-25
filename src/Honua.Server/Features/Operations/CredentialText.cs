// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Server.Features.Admin.Services;

namespace Honua.Server.Features.Operations;

// Finds the credentials in a text and replaces each value, so that everything around it stays readable.
internal static partial class CredentialText
{
    public const string Marker = "[REDACTED]";

    private const int MatchTimeout = 1000;

    private const string AddressCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._~+%!$*^-";

    private const string Names =
        "(password|passwd|pwd|psw|passphrase|secret|token|credential|authorization|dsn|(api|private|access|account|secret)[_-]?key|connection[_-]?string)";

    // A password may hold any of these characters, so what follows them must also show that the value is over.
    private const string TextEnd = @"\s*\z|(&amp;|[&;])\s*(\z|[\w.-][\w .-]*=)|,(\s|\z)|</|[""')\]}>](?=[\s""')\]}><,;/]|\z)";

    private const int MaxCredentials = 1000;

    private static readonly SearchValues<char> AddressValue = SearchValues.Create(AddressCharacters);

    private static readonly SearchValues<char> TextValue = SearchValues.Create(AddressCharacters + "/@");

    private static readonly SearchValues<char> KeyFileContent =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/= \t\r\n\\");

    private static readonly SearchValues<char> WordEnds = SearchValues.Create(" \t\r\n\"'<>");

    private static readonly SearchValues<char> HostEnds = SearchValues.Create(":/?#@ \t\r\n\"<>");

    private static readonly SearchValues<char> PortEnds = SearchValues.Create("/?#@ \t\r\n\"<>");

    private static readonly SearchValues<char> UserInfoStops = SearchValues.Create("@ \t\r\n\"<>");

    internal sealed record Replacement(string Text, IReadOnlyList<string> Values)
    {
        public bool IsComplete { get; init; } = true;
    }

    // A setting such as 'maxTokens' or 'tokenLifetimeMinutes' only mentions a credential.
    public static bool IsCredentialName(string name) => CredentialName().IsMatch(name);

    public static bool IsMarker(string text) => AnyMarker().IsMatch(text);

    // A path such as 'ParcelBoundaries2026/layers/17' is readable.
    public static bool IsOpaque(string text)
        => ConfigurationSecretRedactor.LooksLikeHighEntropySecret(text)
            && !text.Split(['/', '-', '_']).All(static part => Words().IsMatch(part));

    // The replacement is complete when each value has a clear end.
    public static Replacement Replace(string text)
    {
        var shown = new StringBuilder(text.Length);
        var values = new List<string>();
        var limit = FindUnclearUserInfo(text) ?? text.Length;
        var (position, found) = (0, 0);
        for (var start = CredentialStart().Match(text); start.Success && start.Index < limit; start = CredentialStart().Match(text, position))
        {
            var valueStart = start.Index + start.Length;
            shown.Append(text, position, valueStart - position);
            var valueEnd = text.AsSpan(valueStart).StartsWith(Marker, StringComparison.Ordinal)
                ? valueStart
                : FindEnd(text, start);
            if (valueEnd is not { } end || ++found > MaxCredentials)
            {
                return new Replacement(shown.Append(Marker).ToString(), values) { IsComplete = false };
            }

            if (end > valueStart)
            {
                shown.Append(Marker);
                values.Add(text[valueStart..end]);
            }

            position = end;
        }

        shown.Append(text, position, Math.Max(limit - position, 0));
        return limit == text.Length
            ? new Replacement(shown.ToString(), values)
            : new Replacement(shown.Append(Marker).ToString(), values) { IsComplete = false };
    }

    // In 'scheme://name:value' a later '@' says that the value is a password, also when it holds '/', '?' or '#'.
    private static int? FindUnclearUserInfo(string text)
    {
        var stop = 0;
        for (var scheme = text.IndexOf("://", StringComparison.Ordinal); scheme >= 0; scheme = text.IndexOf("://", scheme + 3, StringComparison.Ordinal))
        {
            var host = NextOf(text, scheme + 3, HostEnds);
            if (host == text.Length || text[host] != ':')
            {
                continue;
            }

            var port = NextOf(text, host + 1, PortEnds);
            if (port == text.Length || text[port] is not ('/' or '?' or '#'))
            {
                continue;
            }

            stop = Math.Max(stop, port);
            stop = NextOf(text, stop, UserInfoStops);
            if (stop < text.Length && text[stop] == '@' && !PictureScale().IsMatch(text, stop))
            {
                return host + 1;
            }
        }

        return null;
    }

    private static int NextOf(string text, int start, SearchValues<char> characters)
    {
        var length = text.AsSpan(start).IndexOfAny(characters);
        return length < 0 ? text.Length : start + length;
    }

    private static int? FindEnd(string text, Match start)
    {
        var valueStart = start.Index + start.Length;
        if (start.Groups["keyFile"].Success)
        {
            return FindKeyFileEnd(text, valueStart);
        }

        if (start.Groups["signedToken"].Success)
        {
            return valueStart + SignedToken().Match(text, valueStart).Length;
        }

        var length = text.AsSpan(valueStart).IndexOfAnyExcept(IsInAddress(text, start.Index) ? AddressValue : TextValue);
        var end = length < 0 ? text.Length : valueStart + length;
        while (end > valueStart && end < text.Length && text[end] == '=')
        {
            end++;
        }

        return EndsClearly(text, end, start) ? end : null;
    }

    private static int? FindKeyFileEnd(string text, int start)
    {
        var length = text.AsSpan(start).IndexOf("-----END ", StringComparison.Ordinal);
        return length < 0 || text.AsSpan(start, length).ContainsAnyExcept(KeyFileContent) ? null : start + length;
    }

    private static bool EndsClearly(string text, int end, Match start)
    {
        if (start.Groups["quote"].Value is [var quote])
        {
            return end < text.Length && text[end] == quote;
        }

        if (start.Value[0] == ':')
        {
            return UserInfoEnd().IsMatch(text, end);
        }

        return (IsInAddress(text, start.Index) ? AddressValueEnd() : TextValueEnd()).IsMatch(text, end);
    }

    private static bool IsInAddress(string text, int index)
    {
        var word = text.AsSpan(0, index);
        word = word[(word.LastIndexOfAny(WordEnds) + 1)..];
        return word.Contains("://", StringComparison.Ordinal) || text.AsSpan(index).StartsWith("://", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\G(" + TextEnd + ")", RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex TextValueEnd();

    [GeneratedRegex(@"\A[a-z]*([A-Z][a-z]+)*\d*\z", RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex Words();

    [GeneratedRegex(@"\A\[redacted(: [\w ]+)?\]\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex AnyMarker();

    // The name of a picture for a sharper screen ends in '@2x'.
    [GeneratedRegex(@"\G@\dx(?=[.?&\s""<>]|\z)", RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex PictureScale();

    [GeneratedRegex(@"\GeyJ[\w-]+(\.[\w-]*){2,4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex SignedToken();

    [GeneratedRegex(@"\G@(?![^/\s?#]*@)", RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex UserInfoEnd();

    [GeneratedRegex(@"\G([&;#\s]|" + TextEnd + ")", RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex AddressValueEnd();

    [GeneratedRegex(
        @"\A(?!(?-i:([Mm]ax|[Mm]in|[Tt]otal|[Ii]nput|[Oo]utput)(?=[A-Z_-]))[\w-]*tokens\z).*" + Names
            + @"s?([_-]?(value|hash|header|pem|text|plain|base64))?([_-]?v?\d+)?\z|\Asas\z",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex CredentialName();

    [GeneratedRegex(
        "(" + Names + @"([_-]?(value|pem))?([_-]?v?\d+)?|credentials|signature|(?<![a-z])sig|(?<=[?&;]([a-z-]{0,24}subscription-)?)key)[ \t]*=[ \t]*(?<quote>[""']?)"
            + @"|authorization[ \t]*:[ \t]*((basic|bearer|digest)[ \t]+)?"
            + @"|(?<![a-z])bearer[ \t]+(?!(tokens?|auth[a-z]*|credentials?)(?![a-z]))(?=[\w.~+/-]{6})"
            + @"|(?<signedToken>(?<![\w-])(?=eyJ[\w-]+\.[\w-]+\.))"
            + "|(?<keyFile>-----BEGIN [A-Z ]{0,40}PRIVATE KEY( BLOCK)?-----)"
            + @"|://([^/\s:@?#]*:(?=[^/\s@?#]+@)|(?=[^/\s:@?#]+@))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex CredentialStart();
}

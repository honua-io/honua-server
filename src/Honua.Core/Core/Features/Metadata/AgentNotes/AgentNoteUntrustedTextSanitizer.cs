// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Core.Features.Metadata.AgentNotes;

public static class AgentNoteUntrustedTextSanitizer
{
    public static string SanitizeSingleLine(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxLength <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(raw.Length, maxLength));
        var pendingSpace = false;

        for (var i = 0; i < raw.Length && builder.Length < maxLength; i++)
        {
            var normalized = NormalizeSingleLineChar(raw[i]);
            if (normalized is null) continue;
            if (normalized == ' ') { pendingSpace = builder.Length > 0; continue; }
            if (pendingSpace)
            {
                if (builder.Length + 1 >= maxLength) break;
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(normalized.Value);
        }

        return builder.ToString().Trim();
    }

    private static char? NormalizeSingleLineChar(char ch)
    {
        if (IsDisallowedFormatOrControl(ch))
        {
            return ch is '\r' or '\n' or '\t' ? ' ' : null;
        }

        return char.IsWhiteSpace(ch) ? ' ' : ch;
    }

    public static string SanitizeIdentifier(string? raw, int maxLength)
    {
        var cleaned = SanitizeSingleLine(raw, maxLength);
        if (cleaned.Length == 0)
        {
            return "unknown";
        }

        var builder = new StringBuilder(cleaned.Length);
        for (var i = 0; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (IsAllowedIdentifierChar(ch))
            {
                builder.Append(ch);
            }
            else if (builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        var result = builder.ToString().Trim('_');
        if (result.Length == 0 || !char.IsAsciiLetterOrDigit(result[0]))
        {
            result = "id_" + result;
        }

        return result.Length <= maxLength ? result : result[..maxLength];
    }

    public static string SanitizeUriPathSegment(string? raw, int maxLength)
    {
        var cleaned = SanitizeSingleLine(raw, maxLength);
        var builder = new StringBuilder(cleaned.Length);
        for (var i = 0; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '/')
            {
                if (ch == '/' && (builder.Length == 0 || builder[^1] == '/'))
                {
                    continue;
                }

                builder.Append(ch);
            }
            else if (builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        var result = builder.ToString().Trim('/');
        while (result.Contains("..", StringComparison.Ordinal))
        {
            result = result.Replace("..", "_", StringComparison.Ordinal);
        }

        return result.Length == 0 ? "layer" : result;
    }

    public static string EscapeMarkdownInline(string? raw, int maxLength)
    {
        var cleaned = SanitizeSingleLine(raw, maxLength);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(cleaned.Length + 8);
        for (var i = 0; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (ch is '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '#' or '|')
            {
                builder.Append('\\');
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private static bool IsDisallowedFormatOrControl(char ch)
    {
        if (ch < 0x20 || (ch >= 0x7F && ch <= 0x9F))
        {
            return true;
        }

        return ch is >= '\u200B' and <= '\u200F'
            or >= '\u202A' and <= '\u202E'
            or >= '\u2066' and <= '\u2069'
            or '\u061C'
            or '\uFEFF';
    }

    private static bool IsAllowedIdentifierChar(char ch)
        => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or ':' or '/' or '-';
}

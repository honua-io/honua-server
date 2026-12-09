// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Honua.Ai.Protocols.Mcp.Tools;

// An agent fixes a bad call from the field it names, so argument errors name the field and never echo the
// serializer's message, which carries server type names.
internal static partial class McpArgumentErrors
{
    private const string MissingRequiredMarker = "missing required properties including:";

    public static string Describe(JsonException exception, string invalidPrefix)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (FieldName(exception.Path) is { } field)
        {
            return $"{invalidPrefix}: '{field}' has the wrong type or format.";
        }

        var missing = MissingRequiredFields(exception.Message);
        return missing.Count switch
        {
            0 => $"{invalidPrefix}: the JSON could not be read.",
            1 => $"{invalidPrefix}: '{missing[0]}' is required.",
            _ => $"{invalidPrefix}: {string.Join(", ", missing.Select(static name => $"'{name}'"))} are required.",
        };
    }

    private static string? FieldName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "$")
        {
            return null;
        }

        return path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path.TrimStart('$');
    }

    private static List<string> MissingRequiredFields(string message)
    {
        var marker = message.IndexOf(MissingRequiredMarker, StringComparison.Ordinal);
        if (marker < 0)
        {
            return [];
        }

        return QuotedName().Matches(message[(marker + MissingRequiredMarker.Length)..])
            .Select(static match => match.Groups["name"].Value)
            .ToList();
    }

    [GeneratedRegex("'(?<name>[^']{1,128})'", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex QuotedName();
}

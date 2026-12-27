// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.Oracle.Features.FeatureStore.Services;

internal static partial class OracleIdentifier
{
    internal const int MaxIdentifierBytes = 128;

    private static readonly Regex _identifierRegex = IdentifierPattern();

    public static bool IsValid(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && Encoding.UTF8.GetByteCount(value) <= MaxIdentifierBytes
            && _identifierRegex.IsMatch(value);

    public static void EnsureValid(string value, string label)
    {
        if (!string.IsNullOrWhiteSpace(value) && Encoding.UTF8.GetByteCount(value) > MaxIdentifierBytes)
        {
            throw new ArgumentException(
                $"Invalid Oracle {label} '{value}'. Identifiers must not exceed {MaxIdentifierBytes} UTF-8 bytes.");
        }

        if (!IsValid(value))
        {
            throw new ArgumentException(
                $"Invalid Oracle {label} '{value}'. Identifiers must match [A-Za-z_][A-Za-z0-9_]* and not exceed {MaxIdentifierBytes} UTF-8 bytes.");
        }
    }

    public static string Quote(string identifier)
    {
        EnsureValid(identifier, "identifier");
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public static string QuoteAttribute(string identifier)
    {
        if (!FeatureFieldNameSyntax.IsValid(identifier))
        {
            throw new ArgumentException($"Invalid Oracle attribute column '{identifier}'.");
        }

        if (Encoding.UTF8.GetByteCount(identifier) > MaxIdentifierBytes)
        {
            throw new ArgumentException(
                $"Invalid Oracle attribute column '{identifier}'. Identifiers must not exceed {MaxIdentifierBytes} UTF-8 bytes.");
        }

        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();
}

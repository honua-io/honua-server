// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.SqlServer.Features.FeatureStore.Services;

internal static partial class SqlServerIdentifier
{
    private static readonly Regex _identifierRegex = IdentifierPattern();

    public static bool IsValid(string? value)
        => !string.IsNullOrWhiteSpace(value) && _identifierRegex.IsMatch(value);

    public static void EnsureValid(string value, string label)
    {
        if (!IsValid(value))
        {
            throw new ArgumentException(
                $"Invalid SQL Server {label} '{value}'. Identifiers must match [A-Za-z_][A-Za-z0-9_]*.");
        }
    }

    public static string Quote(string identifier)
    {
        EnsureValid(identifier, "identifier");
        return "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    public static string QuoteAttribute(string identifier)
    {
        if (!FeatureFieldNameSyntax.IsValid(identifier))
        {
            throw new ArgumentException($"Invalid SQL Server attribute column '{identifier}'.");
        }

        return "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    // Only for one physical name from the resource schema. Request fields
    // must still resolve to a published name and pass QuoteAttribute.
    public static string QuoteSourceColumn(string column)
    {
        if (string.IsNullOrWhiteSpace(column) || column.Length > 128 || column.Any(char.IsControl))
        {
            throw new ArgumentException("Invalid SQL Server source column name.", nameof(column));
        }

        return "[" + column.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();
}

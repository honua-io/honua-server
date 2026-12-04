// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;

namespace Honua.Core.Features.Import.Domain;

// The one rule for an import target table name, checked by the endpoints (to answer 400 with the
// reason) and by the import service.
public static class ImportTableNameRule
{
    public const int MaxLength = 63;

    private static readonly FrozenSet<string> ReservedWords = new[]
    {
        "SELECT", "INSERT", "UPDATE", "DELETE", "DROP", "CREATE", "ALTER", "TABLE", "INDEX", "VIEW", "DATABASE", "SCHEMA"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static string? FindViolation(string? tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return "Table name is required.";
        }

        if (tableName.Length > MaxLength)
        {
            return $"Table name must be at most {MaxLength} characters.";
        }

        if (!char.IsAsciiLetter(tableName[0]) || !tableName.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            return "Table name must start with a letter and contain only ASCII letters, digits and underscores.";
        }

        return ReservedWords.Contains(tableName)
            ? string.Format(CultureInfo.InvariantCulture, "Table name '{0}' is a reserved SQL word; choose another name.", tableName)
            : null;
    }
}

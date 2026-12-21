// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Honua.Core.Features.FileImport.Services;

// The physical table an import of a logical table name writes to.
public static partial class ImportedTableNames
{
    // Reserve enough identifier space for the replace path's `__staging` suffix and
    // its longest `idx_<table>__staging_properties` index name. PostgreSQL silently
    // truncates longer identifiers, which can otherwise make the geometry and
    // properties indexes collide with SQLSTATE 42P07.
    public const int MaxLength = 40;

    // PostgreSQL truncates identifiers beyond this length.
    public const int MaxIdentifierLength = 63;

    // The unshortened name. Imports made before long names were hashed kept it.
    public static string Legacy(string tableName)
        => "imported_" + UnsafeCharacters().Replace(tableName, "_").ToLowerInvariant();

    public static string Current(string tableName)
    {
        var legacy = Legacy(tableName);
        if (legacy.Length <= MaxLength)
        {
            return legacy;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(legacy)))[..12];
        return $"{legacy[..(MaxLength - hash.Length - 1)]}_{hash}";
    }

    // Every table an import of this name can write to.
    public static IReadOnlyList<string> Candidates(string tableName)
    {
        var current = Current(tableName);
        var legacy = Legacy(tableName);
        return legacy == current || legacy.Length > MaxIdentifierLength ? [current] : [current, legacy];
    }

    [GeneratedRegex("[^a-zA-Z0-9_]")]
    private static partial Regex UnsafeCharacters();
}

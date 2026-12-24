// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;

namespace Honua.Db.Postgres.Features.Migration;

internal static class WfsTargetTableNames
{
    private const int MaxIdentifierLength = 63;
    private const int HashLength = 8;

    // Names come from every feature type of the source, not only the selected ones, so a type keeps its table
    // whichever types are imported with it.
    public static IReadOnlyDictionary<string, string> ByFeatureType(IEnumerable<string> featureTypeNames)
    {
        var namesByTable = featureTypeNames
            .Distinct(StringComparer.Ordinal)
            .ToLookup(OgcWfsImportService.BuildTableName, StringComparer.Ordinal);
        var qualifiedNames = namesByTable
            .Where(sharing => sharing.Count() > 1)
            .SelectMany(sharing => sharing)
            .Select(BuildQualifiedName)
            .ToHashSet(StringComparer.Ordinal);

        return namesByTable
            .SelectMany(sharing => sharing.Select(name => (
                Name: name,
                Table: sharing.Count() > 1 || qualifiedNames.Contains(sharing.Key) ? BuildQualifiedName(name) : sharing.Key)))
            .ToDictionary(entry => entry.Name, entry => entry.Table, StringComparer.Ordinal);
    }

    private static string BuildQualifiedName(string featureTypeName)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(featureTypeName)));
        return Qualify(OgcWfsImportService.BuildTableName(featureTypeName.Replace(':', '_')), hash);
    }

    public static string Qualify(string tableName, string hash)
        => $"{tableName[..Math.Min(tableName.Length, MaxIdentifierLength - HashLength - 1)]}_{hash[..HashLength]}";
}

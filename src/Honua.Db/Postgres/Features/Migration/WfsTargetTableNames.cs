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
        => featureTypeNames
            .Distinct(StringComparer.Ordinal)
            .GroupBy(OgcWfsImportService.BuildTableName, StringComparer.Ordinal)
            .SelectMany(sharing => sharing.Count() == 1
                ? sharing.Select(name => (Name: name, Table: sharing.Key))
                : sharing.Select(name => (Name: name, Table: BuildQualifiedName(name))))
            .ToDictionary(entry => entry.Name, entry => entry.Table, StringComparer.Ordinal);

    private static string BuildQualifiedName(string featureTypeName)
    {
        var readable = OgcWfsImportService.BuildTableName(featureTypeName.Replace(':', '_'));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(featureTypeName)))[..HashLength];
        return $"{readable[..Math.Min(readable.Length, MaxIdentifierLength - HashLength - 1)]}_{hash}";
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services;

// Names of the per-geometry-type views over a mixed-geometry table, each of which can be published as a layer.
public static class GeometryFamilyViewNames
{
    private static readonly string[] _families = ["Point", "LineString", "Polygon"];

    public static IReadOnlyList<string> Families => _families;

    public static string ViewName(string table, string family)
    {
        var suffix = family switch
        {
            "Point" => "__honua_pt",
            "LineString" => "__honua_ln",
            "Polygon" => "__honua_pg",
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown geometry family.")
        };
        var stemLength = Math.Min(table.Length, ImportedTableNames.MaxIdentifierLength - suffix.Length);
        return string.Concat(table.AsSpan(0, stemLength), suffix);
    }

    // The table and its geometry-family views: every relation a layer can be published from.
    public static string[] BoundRelations(string table)
        => [.. _families.Select(family => ViewName(table, family)).Prepend(table)];
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Geoprocessing.Domain;

// A PostGIS column declared with a type modifier refuses geometry that has more or fewer ordinates than it declares.
public static class GeometryColumnDimension
{
    // Reads pg_attribute as a and pg_type as t; null when the column accepts any dimension.
    public const string ForceFunctionSql = """
        CASE
            WHEN t.typname NOT IN ('geometry', 'geography') OR a.atttypmod < 0 THEN NULL
            WHEN postgis_typmod_dims(a.atttypmod) = 2 THEN 'ST_Force2D'
            WHEN postgis_typmod_dims(a.atttypmod) = 4 THEN 'ST_Force4D'
            WHEN postgis_typmod_type(a.atttypmod) LIKE '%M' THEN 'ST_Force3DM'
            ELSE 'ST_Force3DZ'
        END
        """;

    public static string Conform(string geometrySql, string? forceFunction)
        => forceFunction is null ? geometrySql : $"{forceFunction}({geometrySql})";
}

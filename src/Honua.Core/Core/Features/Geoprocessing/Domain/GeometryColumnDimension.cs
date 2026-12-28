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

    public static (bool HasZ, bool HasM)? ReadOrdinateMask(byte[]? wkb)
    {
        if (wkb is not { Length: >= 5 })
        {
            return null;
        }

        var typeCode = wkb[0] == 1
            ? BitConverter.ToUInt32(wkb, 1)
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(wkb.AsSpan(1, 4));
        var isoDim = (typeCode & 0x0FFFFFFFu) / 1000u;
        return (isoDim is 1 or 3 || (typeCode & 0x80000000u) != 0,
            isoDim is 2 or 3 || (typeCode & 0x40000000u) != 0);
    }

    public static string? DroppedDimensionsWarning(string? forceFunction, (bool HasZ, bool HasM) input)
    {
        var droppedZ = input.HasZ && forceFunction is "ST_Force2D" or "ST_Force3DM";
        var droppedM = input.HasM && forceFunction is "ST_Force2D" or "ST_Force3DZ";
        return (droppedZ, droppedM) switch
        {
            (true, true) => "Destination geometry column does not store Z or M ordinates; Z and M values were dropped.",
            (true, false) => "Destination geometry column does not store Z ordinates; Z values were dropped.",
            (false, true) => "Destination geometry column does not store M ordinates; M values were dropped.",
            _ => null,
        };
    }
}

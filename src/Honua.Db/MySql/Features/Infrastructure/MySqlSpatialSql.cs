// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Honua.Db.MySql;

namespace Honua.Db.MySql.Features.Infrastructure;

internal static class MySqlSpatialSql
{
    private const string MysqlAxisOrderOption = "'axis-order=long-lat'";
    private const uint WkbPoint = 1;

    public static string AsWkb(string quotedColumn, MySqlEngineFlavor flavor) =>
        flavor == MySqlEngineFlavor.Mysql
            ? $"ST_AsWKB({quotedColumn}, {MysqlAxisOrderOption})"
            : $"ST_AsWKB({quotedColumn})";

    public static string GeomFromWkb(string wkbParam, int srid, MySqlEngineFlavor flavor)
    {
        var sridLiteral = srid.ToString(CultureInfo.InvariantCulture);
        return flavor == MySqlEngineFlavor.Mysql
            ? $"ST_GeomFromWKB({wkbParam}, {sridLiteral}, {MysqlAxisOrderOption})"
            : $"ST_GeomFromWKB({wkbParam}, {sridLiteral})";
    }

    public static bool IsDistanceSphereCompatibleSrid(int srid) =>
        srid is 0 or 4326;

    public const double DistanceSphereRadiusMeters = 6_371_008.8;

    public static bool UsesDistanceSphere(int srid, MySqlEngineFlavor flavor)
        => !(flavor == MySqlEngineFlavor.Mysql && srid == 4326);

    public static string GeodesicDistance(string left, string right, int srid, MySqlEngineFlavor flavor)
    {
        if (!UsesDistanceSphere(srid, flavor))
        {
            return $"ST_Distance({left}, {right})";
        }

        return DistanceSphere(left, right);
    }

    public static void EnsureDistanceFilterGeometrySupported(byte[] wkb, int srid, MySqlEngineFlavor flavor)
    {
        if (!UsesDistanceSphere(srid, flavor))
        {
            return;
        }

        if (TryReadWkbGeometryType(wkb) is { } geometryType && geometryType != WkbPoint)
        {
            throw MySqlUnsupportedFeature.Create(
                "Distance spatial filters on MariaDB or SRID 0 require a Point filter geometry in the MySQL/MariaDB provider. " +
                "ST_Distance_Sphere accepts point geometries only.");
        }
    }

    internal static uint? TryReadWkbGeometryType(ReadOnlySpan<byte> wkb)
    {
        if (wkb.Length < 1 + sizeof(uint) || wkb[0] is not (0 or 1))
        {
            return null;
        }

        var rawType = wkb[0] == 1
            ? BinaryPrimitives.ReadUInt32LittleEndian(wkb.Slice(1, sizeof(uint)))
            : BinaryPrimitives.ReadUInt32BigEndian(wkb.Slice(1, sizeof(uint)));
        var baseType = (rawType & ~0xE0000000u) % 1000u;
        return baseType is >= 1u and <= 7u ? baseType : null;
    }

    public static string DistanceSphere(string left, string right)
    {
        var radius = DistanceSphereRadiusMeters.ToString(CultureInfo.InvariantCulture);
        return $"ST_Distance_Sphere({left}, {right}, {radius})";
    }

    public static string ToPlanar(string geometryExpression)
        => $"ST_SRID({geometryExpression}, 0)";
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal readonly record struct PointEnvelopeSql((string X, string Y) Min, (string X, string Y) Max)
{
    internal string MakeEnvelope(int srid) => $"ST_MakeEnvelope({Min.X}, {Min.Y}, {Max.X}, {Max.Y}, {srid})";

    internal string Intersects(string geometry, string envelope, int? storageSrid = null)
    {
        // GiST boxes round outwards. Recheck both axes at full precision, including the boundary.
        // A mapped point layer can contain other shapes or rows in a different CRS.
        var sridGuard = storageSrid.HasValue ? $" AND ST_SRID({geometry}) = {storageSrid.Value}" : string.Empty;
        return $"{geometry} && {envelope} AND CASE " +
               $"WHEN GeometryType({geometry}) = 'POINT'{sridGuard} THEN " +
               $"ST_X({geometry}) >= {Min.X} AND ST_Y({geometry}) >= {Min.Y} AND " +
               $"ST_X({geometry}) <= {Max.X} AND ST_Y({geometry}) <= {Max.Y} " +
               $"ELSE ST_Intersects({geometry}, {envelope}) END";
    }
}

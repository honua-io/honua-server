// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Geometry;

// The one repair rule for geometry entering Honua in bulk. The structure method fixes each shell and hole on its
// own and cuts the holes from the area they lie in, so a repair never gains area the way the default linework
// method can. Only invalid geometry is repaired, because the repair drops M ordinates.
internal static class GeometryRepairSql
{
    public static string RepairedWhenInvalid(string geometry)
        => $"CASE WHEN ST_IsValid({geometry}) THEN {geometry} ELSE ST_MakeValid({geometry}, 'method=structure') END";
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Geometry;

// The one repair rule for geometry entering Honua in bulk: PostGIS make-valid with the structure method fixes
// each shell and hole on its own and cuts the holes from the area they lie in, so a repair never gains area the
// way the default linework method can when a hole reaches past its shell. Valid input is returned unchanged.
internal static class GeometryRepairSql
{
    public static string Structure(string geometry) => $"ST_MakeValid({geometry}, 'method=structure')";
}

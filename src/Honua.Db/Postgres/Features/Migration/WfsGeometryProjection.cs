// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Migration;

internal readonly record struct WfsGeometryProjection(int SourceSrid, int TargetSrid)
{
    public string ProjectSql(string geometrySql)
    {
        var located = $"ST_SetSRID({geometrySql}, {SourceSrid})";
        return SourceSrid == TargetSrid ? located : $"ST_Transform({located}, {TargetSrid})";
    }
}

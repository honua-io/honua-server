// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed class RasterAntimeridianSqlTests
{
    [UnitTest]
    public void FootprintInCrs_SplitsAntimeridianWrappingFootprintsBeforeTargetTransform()
    {
        var sql = RasterGridFrameSql.FootprintInCrs("r.envelope", "3857");

        sql.Should().Contain("ST_Segmentize");
        sql.Should().Contain("ST_ShiftLongitude(g)");
        sql.Should().Contain("ST_WrapX(s, 180.0, -360.0)");
        sql.Should().Contain("ST_CollectionExtract");
    }

    [UnitTest]
    public void GridsOverRaster_GuardsProjectedSplitAndExtractsUpToTwoPartsWithoutDump()
    {
        var sql = RasterGridFrameSql.GridsOverRaster("i.footprint", "i.grid");

        sql.Should().Contain("ST_GeometryN(fp.geom, 1)");
        sql.Should().Contain("ST_GeometryN(fp.geom, 2)");
        sql.Should().Contain("ST_WrapX(s, 180.0, -360.0)");
        sql.Should().NotContain("ST_Dump");
    }

    [UnitTest]
    public void MercatorTileCandidates_ProjectedSrid_DumpsSplitFootprintParts()
    {
        var projectedSql = RasterGridFrameSql.MercatorTileCandidates("r.envelope", 32660);
        var geographicSql = RasterGridFrameSql.MercatorTileCandidates("r.envelope", 4326);

        projectedSql.Should().Contain("SELECT DISTINCT x, y");
        projectedSql.Should().Contain("ST_WrapX(s, 180.0, -360.0)");
        geographicSql.Should().Contain("ST_ClipByBox2D");
        geographicSql.Should().NotContain("ST_WrapX");
    }

    [UnitTest]
    public void RasterBlockSql_MeetsWindowAndRequestWindow_UseAntimeridianSplitFootprintAndPerPartWidth()
    {
        var blocks = new RasterBlockSql(schemaName: null);
        var meetsSql = RasterBlockSql.MeetsWindow("rd", "tb.geom");
        var windowSql = blocks.RequestWindow("rd", "tb.geom", new RasterOutputSize(256, 256));

        meetsSql.Should().Contain("ST_WrapX(s, 180.0, -360.0)");
        windowSql.Should().Contain("ST_WrapX(s, 180.0, -360.0)");
        windowSql.Should().Contain("ST_NumGeometries(window_request.clipped) = 2");
        windowSql.Should().NotContain("ST_Dump");
    }
}

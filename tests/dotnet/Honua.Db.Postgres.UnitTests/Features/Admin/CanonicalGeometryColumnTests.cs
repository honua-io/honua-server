// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Db.Postgres.UnitTests.Features.Admin;

public sealed class CanonicalGeometryColumnTests
{
    [UnitTest]
    public void CanonicalizeGeometryColumn_WhenCaseDiffers_ReturnsDiscoveredColumnName()
    {
        var tableInfo = new TableInfo
        {
            Schema = "public",
            Table = "parcels",
            GeometryColumn = "geom",
            GeometryType = "POLYGON",
            Srid = 4326,
            Columns = [],
        };

        var result = PostgreSqlLayerPublishingService.CanonicalizeGeometryColumn(" Geom ", tableInfo);

        result.Should().Be("geom");
    }

    [UnitTest]
    public void CanonicalizeGeometryColumn_WhenUnrequested_ReturnsDiscoveredColumnName()
    {
        var tableInfo = new TableInfo
        {
            Schema = "public",
            Table = "parcels",
            GeometryColumn = "shape",
            GeometryType = "POINT",
            Srid = 4326,
            Columns = [],
        };

        PostgreSqlLayerPublishingService.CanonicalizeGeometryColumn(null, tableInfo).Should().Be("shape");
        PostgreSqlLayerPublishingService.CanonicalizeGeometryColumn("   ", tableInfo).Should().Be("shape");
    }

    [UnitTest]
    public void CanonicalizeGeometryColumn_WhenNameDiffers_ReturnsTrimmedRequestedName()
    {
        var tableInfo = new TableInfo
        {
            Schema = "public",
            Table = "parcels",
            GeometryColumn = "geom",
            GeometryType = "POINT",
            Srid = 4326,
            Columns = [],
        };

        PostgreSqlLayerPublishingService.CanonicalizeGeometryColumn(" other ", tableInfo).Should().Be("other");
    }
}

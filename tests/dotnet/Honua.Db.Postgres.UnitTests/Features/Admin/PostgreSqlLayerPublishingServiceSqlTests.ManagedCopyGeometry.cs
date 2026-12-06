// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class PostgreSqlLayerPublishingServiceSqlTests
{
    [UnitTheory]
    [InlineData("Polygon", "MultiPolygon")]
    [InlineData("LineString", "MultiLineString")]
    [InlineData("Point", "Point")]
    [InlineData("MultiPolygon", "MultiPolygon")]
    [InlineData("Geometry", "Geometry")]
    public void ManagedCopyGeometryType_SinglePartPolygonOrLine_PublishesTheMultiType(string sourceType, string published)
        => PostgreSqlLayerPublishingService.ManagedCopyGeometryType(sourceType).Should().Be(published);
}

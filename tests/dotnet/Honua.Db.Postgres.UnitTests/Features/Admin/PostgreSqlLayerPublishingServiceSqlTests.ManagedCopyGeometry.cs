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

    [UnitTest]
    public void QualifyManagedFeaturesTable_ValidSchema_QuotesSchemaAndFeaturesTable()
        => PostgreSqlLayerPublishingService.QualifyManagedFeaturesTable("honua_test_1")
            .Should().Be("\"honua_test_1\".\"features\"");

    [UnitTheory]
    [InlineData("")]
    [InlineData("honua; DROP TABLE features;--")]
    [InlineData("honua\"injected")]
    [InlineData("honua\n")]
    [InlineData("1starts_with_digit")]
    public void QualifyManagedFeaturesTable_InvalidSchema_Throws(string invalidSchema)
    {
        var act = () => PostgreSqlLayerPublishingService.QualifyManagedFeaturesTable(invalidSchema);
        act.Should().Throw<InvalidOperationException>();
    }

    [UnitTest]
    public void ManagedGlobalIdIndex_QualifiedTable_QuotesValidIdentifiers()
    {
        var index = new PostgreSqlLayerPublishingService.ManagedGlobalIdIndex
        {
            FeaturesSchema = "honua_test_1",
            FeaturesTable = "features",
            LayerId = 7,
            Field = "globalid"
        };

        index.QualifiedTable.Should().Be("\"honua_test_1\".\"features\"");
    }

    [UnitTheory]
    [InlineData("honua; DROP TABLE features;--", "features")]
    [InlineData("honua", "features; DROP TABLE features;--")]
    [InlineData("honua\"x", "features")]
    [InlineData("honua", "features\n")]
    public void ManagedGlobalIdIndex_QualifiedTable_InvalidIdentifier_Throws(string schema, string table)
    {
        var index = new PostgreSqlLayerPublishingService.ManagedGlobalIdIndex
        {
            FeaturesSchema = schema,
            FeaturesTable = table,
            LayerId = 7,
            Field = "globalid"
        };

        var act = () => index.QualifiedTable;
        act.Should().Throw<InvalidOperationException>();
    }
}

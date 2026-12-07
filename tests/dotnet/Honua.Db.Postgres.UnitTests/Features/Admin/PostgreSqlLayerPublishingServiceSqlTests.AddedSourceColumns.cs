// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class PostgreSqlLayerPublishingServiceSqlTests
{
    private static readonly TableInfo _renamedStatusTable = new()
    {
        Schema = "public",
        Table = "permits",
        GeometryColumn = "geom",
        Columns =
        [
            new ColumnInfo { Name = "id", DataType = "integer", IsPrimaryKey = true },
            new ColumnInfo { Name = "name", DataType = "text" },
            new ColumnInfo { Name = "state", DataType = "text" },
            new ColumnInfo { Name = "geom", DataType = "USER-DEFINED" },
            new ColumnInfo { Name = "_honua_import_row", DataType = "bigint", IsInternalImportColumn = true },
        ],
    };

    [UnitTest]
    public void FindUnpublishedSourceColumns_ColumnRenamedInTheSource_OffersTheNewName()
    {
        var unpublished = PostgreSqlLayerPublishingService.FindUnpublishedSourceColumns(
            _renamedStatusTable, ["id", "name", "status"], "geom");

        unpublished.Select(static column => column.Name).Should().Equal("state");
    }

    [UnitTest]
    public void FindUnpublishedSourceColumns_PublishedNamesInAnotherCase_AreNotOffered()
    {
        var unpublished = PostgreSqlLayerPublishingService.FindUnpublishedSourceColumns(
            _renamedStatusTable, ["ID", "Name", "STATE"], "geom");

        unpublished.Should().BeEmpty();
    }

    [UnitTest]
    public void FindUnpublishedSourceColumns_NeverOffersTheGeometryOrImportColumns()
    {
        var unpublished = PostgreSqlLayerPublishingService.FindUnpublishedSourceColumns(_renamedStatusTable, [], "geom");

        unpublished.Select(static column => column.Name).Should().Equal("id", "name", "state");
    }
}

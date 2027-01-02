// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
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

    [UnitTest]
    public void ResolveSelectedColumns_ColumnsDifferingOnlyByCase_MatchesExactNameAndRejectsAmbiguousCase()
    {
        List<ColumnInfo> columns =
        [
            new ColumnInfo { Name = "id", DataType = "integer", IsPrimaryKey = true },
            new ColumnInfo { Name = "ID", DataType = "text" },
            new ColumnInfo { Name = "name", DataType = "text" },
        ];

        var selected = PostgreSqlLayerPublishingService.ResolveSelectedColumns(columns, ["id", "name"]);
        selected.Select(static column => column.Name).Should().Equal("id", "name");

        var ambiguous = () => PostgreSqlLayerPublishingService.ResolveSelectedColumns(columns, ["Id"]);
        ambiguous.Should().Throw<LayerPublishingException>()
            .Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Validation);
    }

    [UnitTest]
    public void CreateWidenedFieldsCommand_UsesSourceColumnAliasesAndPgCatalogMaterializedViews()
    {
        var sourceColumns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["pop_2020"] = "pop-2020",
            ["source_objectid"] = "objectid",
        };
        var aliasedSource = PostgreSqlLayerPublishingService.ResolveWidenedSourceColumnName(sourceColumns, "pop_2020");
        var unaliasedSource = PostgreSqlLayerPublishingService.ResolveWidenedSourceColumnName(sourceColumns, "metric");
        aliasedSource.Should().Be("pop-2020");
        unaliasedSource.Should().Be("metric");

        var fields = new List<PostgreSqlLayerPublishingService.PublishedWholeNumberField>
        {
            new()
            {
                LayerId = 1,
                FieldName = "pop_2020",
                SourceColumn = aliasedSource,
                PublishedType = MetadataV2FieldType.Integer,
                SourceTable = ("public", "census_mv"),
            },
            new()
            {
                LayerId = 2,
                FieldName = "metric",
                SourceColumn = unaliasedSource,
                PublishedType = MetadataV2FieldType.Integer,
                SourceTable = ("public", "census_mv"),
            },
        };

        using var command = PostgreSqlLayerPublishingService.CreateWidenedFieldsCommand(null, fields);

        command.CommandText.Should().NotContain("information_schema.columns");
        command.CommandText.Should().Contain("pg_catalog.pg_attribute");
        command.CommandText.Should().Contain("pg_catalog.pg_class");
        command.CommandText.Should().Contain("c.relkind IN ('r', 'v', 'm', 'f', 'p')");
        command.Parameters["@columns"].Value.Should().BeEquivalentTo(new[] { "pop-2020", "metric" });
    }
}

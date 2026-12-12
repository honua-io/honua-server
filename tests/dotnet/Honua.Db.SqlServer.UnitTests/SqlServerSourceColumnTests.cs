// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.SqlServer.Features.FeatureStore.Services;

namespace Honua.Db.SqlServer.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class SqlServerSourceColumnTests
{
    [Fact]
    public void FromStorage_LayerDiscriminator_RejectsUnscopedAccess()
    {
        var storage = new FeatureStorageMapping("parcels", LayerDiscriminatorColumn: "layer_id", LayerDiscriminatorValue: 7);
        Assert.Throws<NotSupportedException>(() => SqlServerLayerMapping.FromStorage(7, storage));
    }

    [Fact]
    public void FromStorage_DocumentAttributes_RejectsFlatColumnAccess()
    {
        var storage = new FeatureStorageMapping("parcels", AttributesColumn: "attributes");
        Assert.Throws<NotSupportedException>(() => SqlServerLayerMapping.FromStorage(7, storage));
    }

    [Fact]
    public void BuildSelectQuery_DistinctWithSourceColumns_UsesPublicAliasInPageAndCount()
    {
        var mapping = Map("geo.Na]me");
        var query = new FeatureQuery { Distinct = true, OutFields = ["name"], OrderBy = [OrderByClause.Asc("name")] };
        var page = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, ["name"]);
        var count = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query, ["name"]);

        Assert.Equal("objectid", mapping.PrimaryKeyColumn);
        Assert.Equal("[Actual Id]", mapping.QuotedPrimaryKeyColumn);
        Assert.Contains("[geo.Na]]me] AS [name]", page.Sql, StringComparison.Ordinal);
        Assert.Contains("[geo.Na]]me] AS [name]", count.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY [name] ASC", page.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Actual Id")]
    [InlineData("SHAPE")]
    [InlineData("LaBel")]
    [InlineData(" ")]
    [InlineData("bad\0name")]
    public void FromBinding_ReservedDuplicateOrInvalidSourceColumn_RejectsMapping(string source)
        => Assert.Throws<ArgumentException>(() => Map(source));

    private static SqlServerLayerMapping Map(string source) => SqlServerLayerMapping.FromBinding(
        7,
        new FeatureStorageMapping("parcels", PrimaryKeyColumn: "Actual Id", GeometryColumn: "shape"),
        new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "Parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", SourceColumn = "Actual Id", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", SourceColumn = source, Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "label", Type = MetadataV2FieldType.String }
            ]
        });
}

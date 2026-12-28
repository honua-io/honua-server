// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Oracle.Features.FeatureStore;
using Honua.Db.Oracle.Features.FeatureStore.Services;

namespace Honua.Db.Oracle.Tests;

[Trait("Tier", "Fast")]
public sealed class OracleMultiDbAuditTests
{
    private const int TestLayerId = 42;

    [Fact]
    public void ResolveAttributeColumns_PrimaryKeyCaseMismatch_ExcludesPrimaryKeyAndGeometry()
    {
        var resource = CreateResource(
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "ObjectId", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "SHAPE", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] }
        ]);

        var columns = OracleFeatureStore.ResolveAttributeColumns(resource, "OBJECTID");

        Assert.Equal(["name", "area"], columns);
    }

    [Fact]
    public void ResolveAttributeColumns_LowercaseStoragePrimaryKeyWithUppercaseSchemaField_ExcludesPrimaryKey()
    {
        var resource = CreateResource(
        [
            new MetadataV2Field { Name = "OBJECTID", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String }
        ]);

        var columns = OracleFeatureStore.ResolveAttributeColumns(resource, "objectid");

        Assert.Equal(["status"], columns);
    }

    [Fact]
    public void BuildSelectQuery_WithResolvedColumnsOnUppercaseOraclePk_DoesNotLeakLowercasePrimaryKey()
    {
        var storage = new LayerStorageMapping(
            TableName: "PARCELS",
            SchemaName: "GIS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: 4326);
        var mapping = OracleLayerMapping.FromStorage(TestLayerId, storage);
        var resource = CreateResource(
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] }
        ]);

        var attributeColumns = OracleFeatureStore.ResolveAttributeColumns(resource, mapping.PrimaryKeyColumn);
        var query = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, new FeatureQuery(), attributeColumns);

        Assert.Contains("SELECT \"OBJECTID\" AS \"__objectid\"", query.Sql, StringComparison.Ordinal);
        Assert.Contains("\"name\"", query.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"objectid\"", query.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void OracleIdentifier_IsValid_Enforces128ByteUtf8Limit()
    {
        var atLimit = new string('A', OracleIdentifier.MaxIdentifierBytes);
        var overLimit = new string('A', OracleIdentifier.MaxIdentifierBytes + 1);

        Assert.True(OracleIdentifier.IsValid(atLimit));
        Assert.False(OracleIdentifier.IsValid(overLimit));
    }

    [Fact]
    public void OracleIdentifier_EnsureValid_RejectsOver128BytesWithClearMessage()
    {
        var overLimit = "TBL_" + new string('X', OracleIdentifier.MaxIdentifierBytes);

        var ex = Assert.Throws<ArgumentException>(() => OracleIdentifier.EnsureValid(overLimit, "table name"));

        Assert.Contains("128 UTF-8 bytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OracleIdentifier_Quote_RejectsOver128Bytes()
    {
        var overLimit = new string('B', OracleIdentifier.MaxIdentifierBytes + 1);

        Assert.Throws<ArgumentException>(() => OracleIdentifier.Quote(overLimit));
    }

    [Fact]
    public void OracleIdentifier_QuoteAttribute_Enforces128ByteLimitForAsciiAndMultiByteUtf8()
    {
        var asciiAtLimit = new string('c', OracleIdentifier.MaxIdentifierBytes);
        var asciiOverLimit = new string('c', OracleIdentifier.MaxIdentifierBytes + 1);
        var utf8AtLimit = new string('\u00e9', OracleIdentifier.MaxIdentifierBytes / 2);
        var utf8OverLimit = new string('\u00e9', (OracleIdentifier.MaxIdentifierBytes / 2) + 1);

        Assert.Equal(OracleIdentifier.MaxIdentifierBytes, Encoding.UTF8.GetByteCount(utf8AtLimit));
        Assert.True(Encoding.UTF8.GetByteCount(utf8OverLimit) > OracleIdentifier.MaxIdentifierBytes);

        Assert.Equal($"\"{asciiAtLimit}\"", OracleIdentifier.QuoteAttribute(asciiAtLimit));
        Assert.Equal($"\"{utf8AtLimit}\"", OracleIdentifier.QuoteAttribute(utf8AtLimit));
        Assert.Throws<ArgumentException>(() => OracleIdentifier.QuoteAttribute(asciiOverLimit));

        var ex = Assert.Throws<ArgumentException>(() => OracleIdentifier.QuoteAttribute(utf8OverLimit));
        Assert.Contains("128 UTF-8 bytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OracleLayerMapping_FromStorage_RejectsOver128ByteIdentifiers()
    {
        var tooLong = new string('P', OracleIdentifier.MaxIdentifierBytes + 1);

        Assert.Throws<ArgumentException>(() => OracleLayerMapping.FromStorage(
            TestLayerId,
            new LayerStorageMapping(TableName: tooLong, PrimaryKeyColumn: "OBJECTID", GeometryColumn: "SHAPE", StorageSrid: 4326)));
        Assert.Throws<ArgumentException>(() => OracleLayerMapping.FromStorage(
            TestLayerId,
            new LayerStorageMapping(TableName: "PARCELS", SchemaName: tooLong, PrimaryKeyColumn: "OBJECTID", GeometryColumn: "SHAPE", StorageSrid: 4326)));
        Assert.Throws<ArgumentException>(() => OracleLayerMapping.FromStorage(
            TestLayerId,
            new LayerStorageMapping(TableName: "PARCELS", PrimaryKeyColumn: tooLong, GeometryColumn: "SHAPE", StorageSrid: 4326)));
        Assert.Throws<ArgumentException>(() => OracleLayerMapping.FromStorage(
            TestLayerId,
            new LayerStorageMapping(TableName: "PARCELS", PrimaryKeyColumn: "OBJECTID", GeometryColumn: tooLong, StorageSrid: 4326)));
    }

    private static MetadataV2Object CreateResource(IReadOnlyList<MetadataV2Field> fields)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-oracle-parcels", Name = "Parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = fields
        };
}

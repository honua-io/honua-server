// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class DatabaseSchemaTests
{
    [Fact]
    public void GetFeaturesTableName_WithValidSchema_QuotesSchemaAndTable()
    {
        var tableName = DatabaseSchema.GetFeaturesTableName("tenant_01");

        tableName.Should().Be("\"tenant_01\".\"features\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("honua")]
    [InlineData("  honua  ")]
    public void GetFeaturesTableName_WithUnsetOrDefaultHonuaSchema_QualifiesInHonuaSchema(string? schemaName)
    {
        PostgresSchemaConfiguration.ResolveFeatureStoreSchema(schemaName).Should().Be("honua");
        DatabaseSchema.GetFeaturesTableName(schemaName).Should().Be("\"honua\".\"features\"");
    }

    [Fact]
    public void GetFeaturesTableName_WithCaseDistinctHonuaSchema_QuotesSchemaAndTable()
    {
        PostgresSchemaConfiguration.ResolveFeatureStoreSchema("Honua").Should().Be("Honua");
        DatabaseSchema.GetFeaturesTableName("Honua").Should().Be("\"Honua\".\"features\"");
    }

    [Theory]
    [InlineData("tenant;DROP TABLE features")]
    [InlineData("tenant-name")]
    [InlineData("\"tenant\"")]
    public void GetFeaturesTableName_WithUnsafeSchema_Throws(string schemaName)
    {
        var action = () => DatabaseSchema.GetFeaturesTableName(schemaName);

        action.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("features;DROP TABLE services")]
    [InlineData("layer-fields")]
    [InlineData("\"features\"")]
    public void GetQualifiedTableName_WithUnsafeTableName_Throws(string tableName)
    {
        var action = () => DatabaseSchema.GetQualifiedTableName(tableName);

        action.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(null, "\"honua\".features", "honua")]
    [InlineData("honua", "\"honua\".features", "honua")]
    [InlineData("custom_meta", "\"custom_meta\".features", "custom_meta")]
    public void FeatureStoreComponents_ExplicitHonuaMatchesUnset_CustomSchemaQualifies(
        string? configuredSchema, string expectedFeaturesTable, string expectedCacheSchema)
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var dataAccess = new FeatureDataAccess(new FeatureDataAccessDependencies(
            provider,
            new GeometryProcessor(),
            Substitute.For<IFeatureCacheManager>(),
            new DefaultObjectPoolProvider().Create(new DictionaryPooledObjectPolicy()),
            null,
            NullLogger<FeatureDataAccess>.Instance,
            null,
            null,
            null,
            configuredSchema));
        var cacheManager = new FeatureCacheManager(provider, NullLogger<FeatureCacheManager>.Instance, configuredSchema);
        var attachmentStore = new PostgresAttachmentStore(
            provider,
            fileStorage: null,
            NullLogger<PostgresAttachmentStore>.Instance,
            schemaName: configuredSchema,
            schemaOptions: new AttachmentStoreSchemaOptions(configuredSchema ?? "honua", configuredSchema));

        ReadPrivateField<string>(dataAccess, "_tableName").Should().Be(expectedFeaturesTable);
        ReadPrivateField<string?>(cacheManager, "_tableSchema").Should().Be(expectedCacheSchema);
        ReadPrivateField<string>(attachmentStore, "_featureTable").Should().Be(expectedFeaturesTable);
    }

    [Theory]
    [InlineData("id", "objectid")]
    [InlineData("ID", "objectid")]
    [InlineData("Id", "objectid")]
    [InlineData("objectid", "objectid")]
    [InlineData("OBJECTID", "objectid")]
    [InlineData("object_id", "objectid")]
    [InlineData("OBJECT_ID", "objectid")]
    [InlineData("Object_Id", "objectid")]
    [InlineData("layerid", "layer_id")]
    [InlineData("LAYERID", "layer_id")]
    [InlineData("layer_id", "layer_id")]
    [InlineData("LAYER_ID", "layer_id")]
    [InlineData("geometry", "geometry")]
    [InlineData("GEOMETRY", "geometry")]
    [InlineData("CustomField", "CustomField")]
    [InlineData("", "")]
    public void MapFieldName_StandardColumns_IgnoresCase(string fieldName, string expected)
    {
        DatabaseSchema.MapFieldName(fieldName).Should().Be(expected);
    }

    private static T ReadPrivateField<T>(object instance, string fieldName)
        => (T)instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
}

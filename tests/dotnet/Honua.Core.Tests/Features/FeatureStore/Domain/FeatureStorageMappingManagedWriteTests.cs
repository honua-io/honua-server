// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.FeatureStore.Domain;

[Protocol(ProtocolNames.TestQuality)]
public sealed class FeatureStorageMappingManagedWriteTests
{
    [UnitTest]
    [Operation(Operations.Create)]
    public void SupportsManagedWrites_MappingWithNoSourceBackedOption_IsWritable()
    {
        var mapping = new FeatureStorageMapping("parcels", SchemaName: "public");

        mapping.IsSourceBacked.Should().BeFalse();
        mapping.SupportsManagedWritesInSchema("honua").Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SupportsManagedWrites_SourceBackedOntoSharedFeaturesTable_IsWritable()
    {
        // The shape the publish path produces for a layer stored in the managed feature
        // store: source-backed onto the shared 'features' table, attributes in JSONB and
        // rows separated by the layer discriminator. Reads and managed writes both land on
        // those rows, so the write is readable back.
        var mapping = new FeatureStorageMapping(
            TableName: "features",
            SchemaName: "honua",
            AttributesColumn: "attributes",
            LayerDiscriminatorColumn: "layer_id",
            LayerDiscriminatorValue: 7,
            ProviderOptions: new Dictionary<string, string>
            {
                [FeatureStorageMapping.SourceBackedOption] = "true"
            });

        mapping.IsSourceBacked.Should().BeTrue();
        mapping.SupportsManagedWritesInSchema("honua").Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SupportsManagedWrites_SourceBackedOntoExternalTable_IsNotWritable()
    {
        // The shape the publish path produces for a layer published over a user table: the
        // serving protocols read public.parcels while the managed writer would write the
        // shared features table, so an accepted write could never be read back.
        var mapping = new FeatureStorageMapping(
            TableName: "parcels",
            SchemaName: "public",
            PrimaryKeyColumn: "id",
            GeometryColumn: "geom",
            ProviderOptions: new Dictionary<string, string>
            {
                [FeatureStorageMapping.SourceBackedOption] = "true"
            });

        mapping.IsSourceBacked.Should().BeTrue();
        mapping.SupportsManagedWritesInSchema("honua").Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SupportsManagedWrites_SharedTableNameComparisonIgnoresCase()
    {
        // Every name the predicate compares — table, attributes column and layer
        // discriminator column — is matched without regard to case.
        var mapping = new FeatureStorageMapping(
            TableName: "FEATURES",
            SchemaName: "Honua",
            AttributesColumn: "Attributes",
            LayerDiscriminatorColumn: "LAYER_ID",
            LayerDiscriminatorValue: 7,
            ProviderOptions: new Dictionary<string, string>
            {
                [FeatureStorageMapping.SourceBackedOption] = "true"
            });

        mapping.SupportsManagedWritesInSchema("Honua").Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SupportsManagedWrites_SourceBackedExternalTableNamedFeatures_IsNotWritable()
    {
        // A source table may legally have the same unqualified name as the managed table.
        // Without the managed JSONB/discriminator shape, the managed writer's rows are not
        // the rows this mapping serves, regardless of the source table name or schema.
        var mapping = new FeatureStorageMapping(
            TableName: "features",
            SchemaName: "public",
            PrimaryKeyColumn: "id",
            GeometryColumn: "geom",
            ProviderOptions: new Dictionary<string, string>
            {
                [FeatureStorageMapping.SourceBackedOption] = "true"
            });

        mapping.SupportsManagedWritesInSchema("honua").Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SupportsManagedWrites_SharedTableWithoutLayerBinding_IsNotWritable()
    {
        var mapping = new FeatureStorageMapping(
            TableName: "features",
            SchemaName: "honua",
            AttributesColumn: "attributes",
            ProviderOptions: new Dictionary<string, string>
            {
                [FeatureStorageMapping.SourceBackedOption] = "true"
            });

        mapping.SupportsManagedWritesInSchema("honua").Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SupportsManagedWrites_NonBooleanSourceBackedOption_IsWritable()
    {
        // An unparseable option is not a source-backed declaration, so the mapping keeps the
        // managed-store default rather than becoming silently unwritable.
        var mapping = new FeatureStorageMapping(
            TableName: "parcels",
            SchemaName: "public",
            ProviderOptions: new Dictionary<string, string>
            {
                [FeatureStorageMapping.SourceBackedOption] = "yes"
            });

        mapping.IsSourceBacked.Should().BeFalse();
        mapping.SupportsManagedWritesInSchema("honua").Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SupportsManagedWrites_SourceBackedFeaturesTableInExternalSchema_IsNotWritable()
    {
        var mapping = new FeatureStorageMapping(
            TableName: "features",
            SchemaName: "external_schema",
            AttributesColumn: "attributes",
            LayerDiscriminatorColumn: "layer_id",
            LayerDiscriminatorValue: 7,
            ProviderOptions: new Dictionary<string, string>
            {
                [FeatureStorageMapping.SourceBackedOption] = "true"
            });

        mapping.IsManagedFeatureTableInSchema("honua").Should().BeFalse();
        mapping.SupportsManagedWritesInSchema("honua").Should().BeFalse();
        mapping.IsManagedFeatureTableInSchema("external_schema").Should().BeTrue();
        mapping.SupportsManagedWritesInSchema("external_schema").Should().BeTrue();
        mapping.IsManagedFeatureTableInSchema("External_Schema").Should().BeFalse("quoted schema names are case-distinct");
        mapping.IsManagedFeatureTableInSchema(null).Should().BeTrue("without a known schema the name and shape decide");
    }
}

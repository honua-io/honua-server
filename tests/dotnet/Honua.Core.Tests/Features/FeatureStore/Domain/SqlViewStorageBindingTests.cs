// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FeatureStore.Domain;

public sealed class SqlViewStorageBindingTests
{
    [UnitTest]
    public void FromMetadata_SqlViewBinding_ResolvesMappingAndStaysReadOnlyWhenSourceBacked()
    {
        var binding = CreateSourceBackedBinding(MetadataV2StorageType.SqlView, 4326);
        var resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-view", Name = "parcels_view" } };

        var mapping = FeatureStorageMapping.FromMetadata(resource, binding);

        mapping.SchemaName.Should().Be("public");
        mapping.TableName.Should().Be("parcels_view");
        mapping.PrimaryKeyColumn.Should().Be("id");
        mapping.GeometryColumn.Should().Be("geom");
        mapping.StorageSrid.Should().Be(4326);
        mapping.IsSourceBacked.Should().BeTrue();
        mapping.SupportsManagedWritesInSchema("honua").Should().BeFalse();
    }

    [UnitTest]
    public void FromMetadata_SqlQueryBindingWithoutDefinition_ThrowsInvalidOperationException()
    {
        var binding = CreateSourceBackedBinding(MetadataV2StorageType.SqlQuery, 4326);
        var resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-query", Name = "parcels_query" } };

        var action = () => FeatureStorageMapping.FromMetadata(resource, binding);

        action.Should().Throw<InvalidOperationException>().WithMessage("*sqlQuery*");
    }

    [UnitTest]
    public void FromMetadata_SqlQueryOnlyInOptionsWithoutTopLevelBinding_ThrowsInvalidOperationException()
    {
        var binding = CreateBindingWithJson(
            MetadataV2StorageType.SqlQuery,
            """
            {
              "primaryKeyColumn": "id",
              "sqlQuery": { "sql": "SELECT id FROM public.parcels" }
            }
            """);
        var resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-query", Name = "parcels_query" } };

        var action = () => FeatureStorageMapping.FromMetadata(resource, binding);

        action.Should().Throw<InvalidOperationException>().WithMessage("*sqlQuery*");
    }

    [UnitTest]
    public void FromMetadata_SqlQueryBindingWithDefinition_ResolvesMappingAndStaysReadOnly()
    {
        var binding = CreateSourceBackedBinding(MetadataV2StorageType.SqlQuery, 4326) with
        {
            SqlQuery = new MetadataV2SqlQueryBinding
            {
                Sql = "SELECT id, name, geom FROM public.parcels WHERE min_area >= :min_area",
                Parameters =
                [
                    new SqlQueryParameterDefinition
                    {
                        Name = "min_area",
                        DefaultValue = "10",
                        ValidationPattern = "^[0-9]+$",
                        DataType = SqlQueryParameterType.Int
                    }
                ]
            }
        };
        var resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-query", Name = "parcels_query" } };

        var mapping = FeatureStorageMapping.FromMetadata(resource, binding);

        mapping.IsSqlQuery.Should().BeTrue();
        mapping.IsSourceBacked.Should().BeTrue();
        mapping.SupportsManagedWritesInSchema("honua").Should().BeFalse();
        mapping.PrimaryKeyColumn.Should().Be("id");
        mapping.GeometryColumn.Should().Be("geom");
        mapping.StorageSrid.Should().Be(4326);
        FeatureStorageMapping.IsServerManagedTable(resource, binding).Should().BeFalse();
    }

    [UnitTest]
    public void IsServerManagedTable_SqlViewWithoutConnectionOrSourceBackedFlag_ReturnsFalse()
    {
        var binding = CreateBindingWithoutSourceFlag(MetadataV2StorageType.SqlView, 4326);
        var resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-view", Name = "parcels_view" } };

        FeatureStorageMapping.IsServerManagedTable(resource, binding).Should().BeFalse();
    }

    [UnitTest]
    public void ManagedWriteStorage_SqlViewBinding_ReportsSourceTableAsReadOnly()
    {
        var binding = CreateBindingWithoutSourceFlag(MetadataV2StorageType.SqlView, 4326) with
        {
            ResourceId = "res-view",
            StorageLayerId = 42,
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-view", Name = "parcels_view" },
            Type = MetadataV2ObjectType.FeatureDataset,
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-view", Name = "parcels_view" },
            ResourceId = "res-view",
            StorageBindingId = binding.Metadata.Id,
        };
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Resources = [resource],
                StorageBindings = [binding],
                Publications = [publication],
            },
            "test",
            DateTimeOffset.UtcNow);

        ManagedWriteStorage.SourceTableOf(snapshot, publication).Should().Be("public.parcels_view");
    }

    [UnitTest]
    public void GraphSnapshot_SqlViewBinding_IndexesAndReturnsStorageSrid()
    {
        var binding = CreateSourceBackedBinding(MetadataV2StorageType.SqlView, 3857) with
        {
            ResourceId = "res-view",
            StorageLayerId = 42,
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-view", Name = "parcels_view" },
            Type = MetadataV2ObjectType.FeatureDataset,
        };
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Resources = [resource],
                StorageBindings = [binding],
            },
            "test",
            DateTimeOffset.UtcNow);

        snapshot.ResolveStorageSrid(42).Should().Be(3857);
    }

    private static MetadataV2StorageBinding CreateSourceBackedBinding(
        MetadataV2StorageType storageType,
        int storageSrid) =>
        CreateBindingWithJson(storageType, $$"""
            {
              "schemaName": "public",
              "tableName": "parcels_view",
              "primaryKeyColumn": "id",
              "geometryColumn": "geom",
              "storageSrid": {{storageSrid}},
              "sourceBacked": true
            }
            """);

    private static MetadataV2StorageBinding CreateBindingWithoutSourceFlag(
        MetadataV2StorageType storageType,
        int storageSrid) =>
        CreateBindingWithJson(storageType, $$"""
            {
              "schemaName": "public",
              "tableName": "parcels_view",
              "primaryKeyColumn": "id",
              "geometryColumn": "geom",
              "storageSrid": {{storageSrid}}
            }
            """);

    private static MetadataV2StorageBinding CreateBindingWithJson(
        MetadataV2StorageType storageType,
        string optionsJson)
    {
        using var options = JsonDocument.Parse(optionsJson);
        return new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-view", Name = "bind-view" },
            StorageType = storageType,
            Locator = "public.parcels_view",
            Options = options.RootElement.EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone()),
        };
    }
}

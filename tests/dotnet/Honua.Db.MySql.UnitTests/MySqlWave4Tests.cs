// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.MySql.Features.FeatureStore;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.MySql.Tests;

[Trait("Tier", "Fast")]
public sealed class MySqlWave4Tests
{
    private const int BoundLayerId = 1;
    private const int OtherLayerId = 2;

    [UnitTest]
    public void BuildQueries_NonDefaultVersionContext_ThrowsNotSupportedAcrossAllBuilders()
    {
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([CreateMapping(BoundLayerId)]));
        var nonDefault = new FeatureQuery
        {
            VersionContext = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "branch-a" }
        };

        Assert.Throws<NotSupportedException>(() => builder.BuildSelectQuery(BoundLayerId, nonDefault));
        Assert.Throws<NotSupportedException>(() => builder.BuildCountQuery(BoundLayerId, nonDefault));
        Assert.Throws<NotSupportedException>(() => builder.BuildObjectIdsQuery(BoundLayerId, nonDefault));
        Assert.Throws<NotSupportedException>(() => builder.BuildExtentQuery(BoundLayerId, nonDefault));
        Assert.Throws<NotSupportedException>(() => builder.BuildOptimizedSelectQuery(BoundLayerId, nonDefault));

        var defaultVersion = new FeatureQuery { VersionContext = VersionContext.Default };
        var select = builder.BuildSelectQuery(BoundLayerId, defaultVersion);
        Assert.Contains("SELECT ", select.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void CreateReaderForBinding_WithBoundDataConnection_ThrowsNotSupported()
    {
        var store = CreateStore(Substitute.For<IFeatureDataAccess>());
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.MySql,
            Name = "tenant-mysql",
            IsActive = true
        };
        var binding = CreateBinding(store, connectionId: null, connection: connection);

        var ex = Assert.Throws<NotSupportedException>(() => store.CreateReaderForBinding(binding));
        Assert.Contains("DataConnection", ex.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void CreateReaderForBinding_WithStorageBindingConnectionId_ThrowsNotSupported()
    {
        var store = CreateStore(Substitute.For<IFeatureDataAccess>());
        var binding = CreateBinding(store, connectionId: "conn-mysql-other", connection: null);

        var ex = Assert.Throws<NotSupportedException>(() => store.CreateReaderForBinding(binding));
        Assert.Contains("connectionId", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void CreateReaderForBinding_WithLayerDiscriminatorColumn_ThrowsArgumentException()
    {
        var store = CreateStore(Substitute.For<IFeatureDataAccess>());
        var binding = CreateBinding(
            store,
            connectionId: null,
            connection: null,
            layerDiscriminatorColumn: "layer_id",
            layerDiscriminatorValue: BoundLayerId);

        var ex = Assert.Throws<ArgumentException>(() => store.CreateReaderForBinding(binding));
        Assert.Contains("layer_id", ex.Message, StringComparison.Ordinal);
        Assert.Contains("shared-table discriminator", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTheory]
    [InlineData("get")]
    [InlineData("query")]
    [InlineData("ids")]
    [InlineData("count")]
    [InlineData("extent")]
    [InlineData("estimates")]
    [InlineData("page")]
    [InlineData("stream")]
    public async Task BoundReader_WithMismatchedLayerId_ThrowsInvalidOperationBeforeDataAccess(string operation)
    {
        var dataAccess = Substitute.For<IFeatureDataAccess>();
        var store = CreateStore(dataAccess);
        var binding = CreateBinding(store, connectionId: null, connection: null);
        var reader = (MySqlFeatureStore)store.CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeReadAsync(reader, OtherLayerId, operation));

        Assert.Contains(BoundLayerId.ToString(CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
        Assert.Contains(OtherLayerId.ToString(CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
        Assert.Empty(dataAccess.ReceivedCalls());
    }

    [UnitTest]
    public async Task BoundReader_WithMatchingLayerIdAndAmbientStorage_ExecutesRead()
    {
        var dataAccess = Substitute.For<IFeatureDataAccess>();
        dataAccess.ExecuteCountQueryAsync(
                Arg.Any<ParameterizedQuery>(),
                Arg.Any<FeatureQuery>(),
                BoundLayerId,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(7L));
        var store = CreateStore(dataAccess);
        var binding = CreateBinding(store, connectionId: null, connection: null);
        var reader = store.CreateReaderForBinding(binding);

        var count = await reader.CountAsync(BoundLayerId, new FeatureQuery());

        Assert.Equal(7L, count);
    }

    private static MySqlFeatureStore CreateStore(IFeatureDataAccess dataAccess)
    {
        var registry = new MySqlLayerMappingRegistry([CreateMapping(BoundLayerId), CreateMapping(OtherLayerId)]);
        var queryBuilder = new MySqlFeatureQueryBuilder(registry);
        return new MySqlFeatureStore(
            queryBuilder,
            dataAccess,
            new LayerReadSecurityResolver(null, null, null, null));
    }

    private static MySqlLayerMapping CreateMapping(int layerId) => new()
    {
        LayerId = layerId,
        TableName = $"parcels_{layerId.ToString(CultureInfo.InvariantCulture)}",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = SpatialConstants.DefaultSrid,
        AttributeColumns = ["name"],
        GeometryType = GeometryType.Point
    };

    private static FeatureProviderBinding CreateBinding(
        IFeatureDataProvider provider,
        string? connectionId,
        DataConnection? connection,
        string? layerDiscriminatorColumn = null,
        int? layerDiscriminatorValue = null)
    {
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "Parcels" } };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "Parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = ["bind-1"],
            SchemaFields =
            [
                new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = false, SemanticRoles = ["geometry.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                PrimaryGeometryField = "geom",
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = MetadataV2SpatialReference.Wgs84
            }
        };
        var storageBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-1", Name = "bind-1" },
            ResourceId = resource.Metadata.Id,
            ConnectionId = connectionId,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "parcels_1",
            StorageLayerId = BoundLayerId
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "Parcels" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = storageBinding.Metadata.Id,
            Identifier = new MetadataV2LayerIdentifier
            {
                Value = BoundLayerId.ToString(CultureInfo.InvariantCulture),
                IsNumeric = true
            }
        };
        var mapping = new FeatureStorageMapping(
            TableName: "parcels_1",
            PrimaryKeyColumn: "id",
            GeometryColumn: "geom",
            StorageSrid: SpatialConstants.DefaultSrid,
            LayerDiscriminatorColumn: layerDiscriminatorColumn,
            LayerDiscriminatorValue: layerDiscriminatorValue);

        return new FeatureProviderBinding(service, resource, publication, storageBinding, mapping, BoundLayerId, provider, connection);
    }

    private static async Task InvokeReadAsync(MySqlFeatureStore store, int layerId, string operation)
    {
        switch (operation)
        {
            case "get":
                await store.GetAsync(layerId, 1);
                break;
            case "query":
                await store.QueryAsync(layerId, new FeatureQuery());
                break;
            case "ids":
                await store.QueryObjectIdsAsync(layerId, new FeatureQuery());
                break;
            case "count":
                await store.CountAsync(layerId, new FeatureQuery());
                break;
            case "extent":
                await store.GetExtentAsync(layerId);
                break;
            case "estimates":
                await store.GetEstimatesAsync(layerId);
                break;
            case "page":
                await store.QueryPageAsync(layerId, new FeatureQuery { Limit = 5 });
                break;
            case "stream":
                await foreach (var _ in store.StreamFeaturesAsync(layerId, new FeatureQuery()))
                {
                    Assert.Fail("Bound reader should reject a mismatched layer before yielding features.");
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }
}

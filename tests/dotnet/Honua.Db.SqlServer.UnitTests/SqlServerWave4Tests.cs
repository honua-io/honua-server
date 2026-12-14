// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.SqlServer.Features.FeatureStore;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Db.SqlServer.Tests;

[Trait("Tier", "Fast")]
public sealed class SqlServerWave4Tests
{
    private const int TestLayerId = 10;
    private static readonly IReadOnlyList<string> _attributeColumns = ["name", "category"];

    [UnitTest]
    public async Task ResolveConnectionStringAsync_MissingBoundConnectionId_FailsClosedWithoutAmbientFallback()
    {
        var factory = new SqlServerConnectionFactory(
            Options.Create(new SqlServerOptions { ConnectionString = "Server=ambient.example;Database=ambient;" }));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(
                new SqlServerConnectionTarget(Connection: null, RequiredConnectionId: "deleted-sql-conn"),
                CancellationToken.None));

        Assert.Contains("deleted-sql-conn", ex.Message, StringComparison.Ordinal);

        var ambient = await factory.ResolveConnectionStringAsync(
            new SqlServerConnectionTarget(Connection: null, RequiredConnectionId: null),
            CancellationToken.None);
        Assert.Equal("Server=ambient.example;Database=ambient;", ambient);
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_InactiveOrEmptyResolvedConnection_FailsClosed()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(string.Empty));
        var factory = new SqlServerConnectionFactory(
            Options.Create(new SqlServerOptions { ConnectionString = "Server=ambient.example;Database=ambient;" }),
            resolver);

        var inactive = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.SqlServer,
            IsActive = false,
            IsEncrypted = false,
            ConnectionString = "Server=bound.example;Database=bound;"
        };
        var emptyResolved = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.SqlServer,
            IsActive = true,
            IsEncrypted = true
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new SqlServerConnectionTarget(inactive), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new SqlServerConnectionTarget(emptyResolved), CancellationToken.None));
    }

    [UnitTheory]
    [InlineData("get")]
    [InlineData("query")]
    [InlineData("ids")]
    [InlineData("count")]
    [InlineData("extent")]
    [InlineData("estimates")]
    public async Task SqlServerFeatureStore_MissingBoundConnection_RefusesAmbientFallbackAcrossAllReads(string operation)
    {
        var options = Options.Create(new SqlServerOptions { ConnectionString = "Server=ambient.example;Database=ambient;" });
        var factory = new SqlServerConnectionFactory(options);
        var dataAccess = new SqlServerFeatureDataAccess(factory, options, NullLogger<SqlServerFeatureDataAccess>.Instance);
        var provider = new SqlServerFeatureStore(dataAccess, v2Provider: null, new LayerReadSecurityResolver(null, null, null, null));

        var missingId = Guid.NewGuid().ToString("D");
        var binding = CreateBinding(provider, geometryColumn: "shape", connectionId: missingId, connection: null);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeReadAsync(reader, operation));
        Assert.Contains(missingId, ex.Message, StringComparison.Ordinal);
        Assert.Contains("SQL Server", ex.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void FromStorage_WithLayerDiscriminatorColumn_ThrowsArgumentException()
    {
        var storage = new FeatureStorageMapping(
            TableName: "shared_parcels",
            SchemaName: "dbo",
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "shape",
            StorageSrid: SpatialConstants.DefaultSrid,
            LayerDiscriminatorColumn: "layer_id",
            LayerDiscriminatorValue: TestLayerId);

        var ex = Assert.Throws<ArgumentException>(() => SqlServerLayerMapping.FromStorage(TestLayerId, storage));

        Assert.Contains("layer_id", ex.Message, StringComparison.Ordinal);
        Assert.Contains("shared-table discriminator", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task BoundReader_WithLayerDiscriminatorColumn_ThrowsArgumentExceptionBeforeConnecting()
    {
        var factory = new RecordingConnectionFactory();
        var dataAccess = new SqlServerFeatureDataAccess(
            factory,
            Options.Create(new SqlServerOptions()),
            NullLogger<SqlServerFeatureDataAccess>.Instance);
        var provider = new SqlServerFeatureStore(dataAccess, v2Provider: null, new LayerReadSecurityResolver(null, null, null, null));
        var binding = CreateBinding(
            provider,
            geometryColumn: "shape",
            connectionId: null,
            connection: null,
            layerDiscriminatorColumn: "layer_id",
            layerDiscriminatorValue: TestLayerId);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        await Assert.ThrowsAsync<ArgumentException>(() => reader.QueryAsync(TestLayerId, new FeatureQuery()));
        Assert.Equal(0, factory.OpenCalls);
    }

    [UnitTest]
    public void BuildQueries_NonDefaultVersionContext_ThrowsNotSupportedAcrossAllBuilders()
    {
        var mapping = CreateSpatialMapping(srid: SpatialConstants.DefaultSrid);
        var nonDefault = new FeatureQuery
        {
            VersionContext = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "branch-a" }
        };

        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, nonDefault, _attributeColumns));

        var defaultVersion = new FeatureQuery { VersionContext = VersionContext.Default };
        var select = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, defaultVersion, _attributeColumns);
        Assert.Contains("SELECT ", select.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildQueries_SpatialLayerWithUnsetSrid_RejectsExplicitOutputSrid()
    {
        var mapping = CreateSpatialMapping(srid: null);

        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildSelectQuery(
            mapping, new FeatureQuery { OutputSrid = 3857 }, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(
            mapping, new FeatureQuery { OutputSrid = 3857 }, _attributeColumns));

        var nonSpatial = SqlServerLayerMapping.FromStorage(
            TestLayerId,
            new FeatureStorageMapping(
                TableName: "attributes_only",
                SchemaName: "dbo",
                PrimaryKeyColumn: "objectid",
                GeometryColumn: null,
                StorageSrid: null));
        var nonSpatialSelect = SqlServerFeatureQueryBuilder.BuildSelectQuery(
            nonSpatial, new FeatureQuery { OutputSrid = 3857 }, _attributeColumns);
        Assert.Contains("CAST(NULL AS varbinary(max))", nonSpatialSelect.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task GetEstimatesAsync_NonSpatialTable_ShortCircuitsExtentAndOpensSingleCountConnection()
    {
        var factory = new RecordingConnectionFactory();
        var dataAccess = new SqlServerFeatureDataAccess(
            factory,
            Options.Create(new SqlServerOptions()),
            NullLogger<SqlServerFeatureDataAccess>.Instance);
        var provider = new SqlServerFeatureStore(dataAccess, v2Provider: null, new LayerReadSecurityResolver(null, null, null, null));
        var binding = CreateBinding(provider, geometryColumn: null, connectionId: null, connection: null);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        await Assert.ThrowsAsync<RecordingConnectionFactory.SentinelException>(
            () => reader.GetEstimatesAsync(TestLayerId));

        Assert.Equal(1, factory.OpenCalls);
    }

    private static SqlServerLayerMapping CreateSpatialMapping(int? srid)
        => SqlServerLayerMapping.FromStorage(
            TestLayerId,
            new FeatureStorageMapping(
                TableName: "parcels",
                SchemaName: "dbo",
                PrimaryKeyColumn: "objectid",
                GeometryColumn: "shape",
                StorageSrid: srid));

    private static FeatureProviderBinding CreateBinding(
        IFeatureDataProvider provider,
        string? geometryColumn,
        string? connectionId,
        DataConnection? connection,
        string? layerDiscriminatorColumn = null,
        int? layerDiscriminatorValue = null)
    {
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "Parcels" } };
        var fields = new List<MetadataV2Field>
        {
            new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new() { Name = "name", Type = MetadataV2FieldType.String }
        };
        if (geometryColumn is not null)
        {
            fields.Add(new MetadataV2Field
            {
                Name = geometryColumn,
                Type = MetadataV2FieldType.Geometry,
                Nullable = true,
                SemanticRoles = ["geometry.primary"]
            });
        }

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "Parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = ["bind-1"],
            SchemaFields = fields,
            Spatial = geometryColumn is null
                ? null
                : new MetadataV2ObjectSpatial
                {
                    PrimaryGeometryField = geometryColumn,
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
            Locator = "dbo.parcels",
            StorageLayerId = TestLayerId
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "Parcels" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = storageBinding.Metadata.Id,
            Identifier = new MetadataV2LayerIdentifier
            {
                Value = TestLayerId.ToString(CultureInfo.InvariantCulture),
                IsNumeric = true
            }
        };
        var mapping = new FeatureStorageMapping(
            TableName: "parcels",
            SchemaName: "dbo",
            PrimaryKeyColumn: "objectid",
            GeometryColumn: geometryColumn,
            StorageSrid: geometryColumn is null ? null : SpatialConstants.DefaultSrid,
            LayerDiscriminatorColumn: layerDiscriminatorColumn,
            LayerDiscriminatorValue: layerDiscriminatorValue);

        return new FeatureProviderBinding(service, resource, publication, storageBinding, mapping, TestLayerId, provider, connection);
    }

    private static Task InvokeReadAsync(IFeatureReader reader, string operation) => operation switch
    {
        "get" => reader.GetAsync(TestLayerId, 1),
        "query" => reader.QueryAsync(TestLayerId, new FeatureQuery()),
        "ids" => reader.QueryObjectIdsAsync(TestLayerId, new FeatureQuery()),
        "count" => reader.CountAsync(TestLayerId, new FeatureQuery()),
        "extent" => reader.GetExtentAsync(TestLayerId),
        "estimates" => reader.GetEstimatesAsync(TestLayerId),
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
    };

    private sealed class RecordingConnectionFactory : ISqlServerConnectionFactory
    {
        public int OpenCalls { get; private set; }

        public Task<SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken)
            => OpenAsync(connection, cancellationToken);

        public Task<SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            OpenCalls++;
            throw new SentinelException();
        }

        public sealed class SentinelException : Exception
        {
        }
    }
}

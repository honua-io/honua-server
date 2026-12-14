// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Oracle.Features.FeatureStore;
using Honua.Db.Oracle.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Oracle.ManagedDataAccess.Client;

namespace Honua.Db.Oracle.Tests;

[Trait("Tier", "Fast")]
public sealed class OracleWave4Tests
{
    private const int TestLayerId = 10;
    private static readonly IReadOnlyList<string> _attributeColumns = ["NAME", "CATEGORY"];
    private static readonly byte[] _pointWkb = [0x01, 0x01, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    [UnitTest]
    public async Task ResolveConnectionStringAsync_InactiveBoundConnection_FailsClosedWithoutAmbientFallback()
    {
        var factory = new OracleConnectionFactory(
            Options.Create(new OracleOptions { ConnectionString = "User Id=ambient;Password=ambient;Data Source=ambient;" }));
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Oracle,
            IsActive = false,
            IsEncrypted = false,
            ConnectionString = "User Id=bound;Password=bound;Data Source=bound;"
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new OracleConnectionTarget(connection), CancellationToken.None));

        Assert.Contains("inactive", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_EncryptedOrSecretRefWithoutResolver_FailsClosed()
    {
        var factory = new OracleConnectionFactory(
            Options.Create(new OracleOptions { ConnectionString = "User Id=ambient;Password=ambient;Data Source=ambient;" }),
            connectionResolver: null);

        var encrypted = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Oracle,
            IsActive = true,
            IsEncrypted = true,
            EncryptedConnectionString = [1, 2, 3]
        };
        var secretRef = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Oracle,
            IsActive = true,
            SecretRef = "secrets/oracle-prod"
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new OracleConnectionTarget(encrypted), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new OracleConnectionTarget(secretRef), CancellationToken.None));
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_ResolverReturnsEmpty_FailsClosed()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(string.Empty));
        var factory = new OracleConnectionFactory(
            Options.Create(new OracleOptions { ConnectionString = "User Id=ambient;Password=ambient;Data Source=ambient;" }),
            resolver);
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Oracle,
            IsActive = true,
            IsEncrypted = true
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new OracleConnectionTarget(connection), CancellationToken.None));
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_MissingBoundConnectionId_FailsClosed()
    {
        var factory = new OracleConnectionFactory(
            Options.Create(new OracleOptions { ConnectionString = "User Id=ambient;Password=ambient;Data Source=ambient;" }));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(
                new OracleConnectionTarget(Connection: null, RequiredConnectionId: "deleted-conn-1"),
                CancellationToken.None));

        var ambient = await factory.ResolveConnectionStringAsync(
            new OracleConnectionTarget(Connection: null, RequiredConnectionId: null),
            CancellationToken.None);
        Assert.Equal("User Id=ambient;Password=ambient;Data Source=ambient;", ambient);
    }

    [UnitTheory]
    [InlineData("get")]
    [InlineData("query")]
    [InlineData("ids")]
    [InlineData("count")]
    [InlineData("extent")]
    [InlineData("estimates")]
    public async Task OracleFeatureStore_MissingBoundConnection_RefusesAmbientFallbackAcrossGuardAndReads(string operation)
    {
        var options = Options.Create(new OracleOptions { ConnectionString = "User Id=ambient;Password=ambient;Data Source=ambient;" });
        var factory = new OracleConnectionFactory(options);
        var dataAccess = new OracleFeatureDataAccess(factory, options, NullLogger<OracleFeatureDataAccess>.Instance);
        var probe = new OracleSpatialMetadataProbe(factory);
        var guard = new OracleSpatialGuard(probe, NullLogger<OracleSpatialGuard>.Instance);
        var provider = new OracleFeatureStore(dataAccess, guard, v2Provider: null, new LayerReadSecurityResolver(null, null, null, null));

        var missingId = Guid.NewGuid().ToString("D");
        var binding = CreateBinding(provider, geometryColumn: "SHAPE", connectionId: missingId, connection: null);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeReadAsync(reader, operation));
        Assert.Contains(missingId, ex.Message, StringComparison.Ordinal);
        Assert.Contains("Oracle", ex.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task OracleFeatureStore_MissingBoundConnection_RefusesAmbientFallbackInDataAccessAfterGuard()
    {
        var options = Options.Create(new OracleOptions { ConnectionString = "User Id=ambient;Password=ambient;Data Source=ambient;" });
        var factory = new OracleConnectionFactory(options);
        var provider = CreateStore(factory, v2Provider: null, probe: new CountingProbe("SDO_GEOMETRY", []));

        var missingId = Guid.NewGuid().ToString("D");
        var binding = CreateBinding(provider, geometryColumn: "SHAPE", connectionId: missingId, connection: null);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.CountAsync(TestLayerId, new FeatureQuery()));
        Assert.Contains(missingId, ex.Message, StringComparison.Ordinal);
        Assert.Contains("Oracle", ex.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void FromStorage_WithLayerDiscriminatorColumn_ThrowsArgumentException()
    {
        var storage = new FeatureStorageMapping(
            TableName: "SHARED_PARCELS",
            SchemaName: "GIS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: SpatialConstants.DefaultSrid,
            LayerDiscriminatorColumn: "layer_id",
            LayerDiscriminatorValue: TestLayerId);

        var ex = Assert.Throws<ArgumentException>(() => OracleLayerMapping.FromStorage(TestLayerId, storage));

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
    public async Task BoundReader_WithPermanentFilterAndNullStorageLayerId_RefusesReadBeforeConnecting(string operation)
    {
        var factory = new RecordingConnectionFactory();
        var provider = CreateStore(factory, v2Provider: null);
        var binding = CreateBinding(
            provider,
            geometryColumn: "SHAPE",
            connectionId: null,
            connection: null,
            storageBindingLayerId: null,
            permanentFilterExpression: "STATUS = 'active'");
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => InvokeReadAsync(reader, operation));

        Assert.Contains("permanent", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Oracle", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, factory.OpenCalls);
    }

    [UnitTest]
    public async Task BoundReader_WithPermanentFilterAndCollidingStorageLayerId_RefusesReadBeforeConnecting()
    {
        var factory = new RecordingConnectionFactory();
        var collidingResource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-other", Name = "Other" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = []
        };
        var collidingBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-other", Name = "bind-other" },
            ResourceId = collidingResource.Metadata.Id,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "GIS.OTHER",
            StorageLayerId = TestLayerId
        };
        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            Resources = [collidingResource],
            StorageBindings = [collidingBinding]
        };
        var v2Provider = new FixedGraphProvider(new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UtcNow));
        var provider = CreateStore(factory, v2Provider);
        var binding = CreateBinding(
            provider,
            geometryColumn: "SHAPE",
            connectionId: null,
            connection: null,
            storageBindingLayerId: null,
            permanentFilterExpression: "REGION = 'north'");
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(
            () => reader.QueryAsync(TestLayerId, new FeatureQuery()));

        Assert.Contains("permanent", ex.Message, StringComparison.OrdinalIgnoreCase);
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

        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildCountQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildExtentQuery(mapping, nonDefault, _attributeColumns));

        var defaultVersion = new FeatureQuery { VersionContext = VersionContext.Default };
        var select = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, defaultVersion, _attributeColumns);
        Assert.Contains("SELECT ", select.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildQueries_SpatialLayerWithUnsetSrid_RejectsExplicitOutputSridAndSpatialFilterSrid()
    {
        var mapping = CreateSpatialMapping(srid: null);

        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping, new FeatureQuery { OutputSrid = 3857 }, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildExtentQuery(
            mapping, new FeatureQuery { OutputSrid = 3857 }, _attributeColumns));

        var spatialQuery = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(_pointWkb, SpatialRelationship.Intersects, srid: 3857)
        };
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, spatialQuery, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildCountQuery(mapping, spatialQuery, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, spatialQuery, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildExtentQuery(mapping, spatialQuery, _attributeColumns));

        var nonSpatial = OracleLayerMapping.FromStorage(
            TestLayerId,
            new FeatureStorageMapping(
                TableName: "ATTRIBUTES_ONLY",
                SchemaName: "GIS",
                PrimaryKeyColumn: "OBJECTID",
                GeometryColumn: null,
                StorageSrid: null));
        var nonSpatialSelect = OracleFeatureQueryBuilder.BuildSelectQuery(
            nonSpatial, new FeatureQuery { OutputSrid = 3857 }, _attributeColumns);
        Assert.Contains("CAST(NULL AS BLOB)", nonSpatialSelect.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task OracleSpatialGuard_NonSpatialTable_SkipsGeometryTypeCheckAndKeepsVersioningProbe()
    {
        var nonSpatialMapping = OracleLayerMapping.FromStorage(
            TestLayerId,
            new FeatureStorageMapping(
                TableName: "LOOKUP_TABLE",
                SchemaName: "GIS",
                PrimaryKeyColumn: "OBJECTID",
                GeometryColumn: null,
                StorageSrid: null));

        var cleanProbe = new CountingProbe(dataType: null, versioningColumns: []);
        var cleanGuard = new OracleSpatialGuard(cleanProbe, NullLogger<OracleSpatialGuard>.Instance);

        await cleanGuard.EnsureStandardSpatialAsync(nonSpatialMapping, default(OracleConnectionTarget), CancellationToken.None);

        Assert.Equal(0, cleanProbe.GeometryTypeCalls);
        Assert.Equal(1, cleanProbe.VersioningCalls);

        var versionedProbe = new CountingProbe(dataType: null, versioningColumns: ["GDB_FROM_DATE"]);
        var versionedGuard = new OracleSpatialGuard(versionedProbe, NullLogger<OracleSpatialGuard>.Instance);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            versionedGuard.EnsureStandardSpatialAsync(nonSpatialMapping, default(OracleConnectionTarget), CancellationToken.None));

        Assert.Contains("GDB_FROM_DATE", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, versionedProbe.GeometryTypeCalls);
        Assert.Equal(1, versionedProbe.VersioningCalls);
    }

    [UnitTest]
    public async Task GetEstimatesAsync_NonSpatialTable_ShortCircuitsExtentAndOpensSingleCountConnection()
    {
        var factory = new RecordingConnectionFactory();
        var probe = new CountingProbe(dataType: null, versioningColumns: []);
        var provider = CreateStore(factory, v2Provider: null, probe: probe);
        var binding = CreateBinding(provider, geometryColumn: null, connectionId: null, connection: null);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        await Assert.ThrowsAsync<RecordingConnectionFactory.SentinelException>(
            () => reader.GetEstimatesAsync(TestLayerId));

        Assert.Equal(1, factory.OpenCalls);
        Assert.Equal(0, probe.GeometryTypeCalls);
        Assert.Equal(1, probe.VersioningCalls);
    }

    private static OracleLayerMapping CreateSpatialMapping(int? srid)
        => OracleLayerMapping.FromStorage(
            TestLayerId,
            new FeatureStorageMapping(
                TableName: "PARCELS",
                SchemaName: "GIS",
                PrimaryKeyColumn: "OBJECTID",
                GeometryColumn: "SHAPE",
                StorageSrid: srid));

    private static OracleFeatureStore CreateStore(
        IOracleConnectionFactory factory,
        IMetadataV2GraphProvider? v2Provider,
        IOracleSpatialMetadataProbe? probe = null)
    {
        var dataAccess = new OracleFeatureDataAccess(
            factory,
            Options.Create(new OracleOptions()),
            NullLogger<OracleFeatureDataAccess>.Instance);
        var guard = new OracleSpatialGuard(
            probe ?? new CountingProbe("SDO_GEOMETRY", []),
            NullLogger<OracleSpatialGuard>.Instance);
        var readSecurity = new LayerReadSecurityResolver(v2Provider, null, null, null);
        return new OracleFeatureStore(dataAccess, guard, v2Provider, readSecurity);
    }

    private static FeatureProviderBinding CreateBinding(
        IFeatureDataProvider provider,
        string? geometryColumn,
        string? connectionId,
        DataConnection? connection,
        int? storageBindingLayerId = TestLayerId,
        string? permanentFilterExpression = null)
    {
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "Parcels" } };
        var fields = new List<MetadataV2Field>
        {
            new() { Name = "OBJECTID", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new() { Name = "NAME", Type = MetadataV2FieldType.String }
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
            PermanentFilter = permanentFilterExpression is null
                ? null
                : new MetadataV2PermanentFilter
                {
                    Expression = permanentFilterExpression,
                    Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
                },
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
            Locator = "GIS.PARCELS",
            StorageLayerId = storageBindingLayerId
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
            TableName: "PARCELS",
            SchemaName: "GIS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: geometryColumn,
            StorageSrid: geometryColumn is null ? null : SpatialConstants.DefaultSrid);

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

    private sealed class FixedGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);
    }

    private sealed class CountingProbe(string? dataType, IReadOnlyList<string> versioningColumns) : IOracleSpatialMetadataProbe
    {
        public int GeometryTypeCalls { get; private set; }

        public int VersioningCalls { get; private set; }

        public Task<string?> GetGeometryColumnTypeAsync(
            OracleLayerMapping mapping,
            DataConnection? dataConnection,
            CancellationToken cancellationToken)
        {
            GeometryTypeCalls++;
            return Task.FromResult(dataType);
        }

        public Task<IReadOnlyList<string>> GetArcSdeVersioningColumnsAsync(
            OracleLayerMapping mapping,
            DataConnection? dataConnection,
            CancellationToken cancellationToken)
        {
            VersioningCalls++;
            return Task.FromResult(versioningColumns);
        }
    }

    private sealed class RecordingConnectionFactory : IOracleConnectionFactory
    {
        public int OpenCalls { get; private set; }

        public Task<OracleConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            OpenCalls++;
            throw new SentinelException();
        }

        public sealed class SentinelException : Exception
        {
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Snowflake.Features.FeatureStore;
using Honua.Db.Snowflake.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Db.Snowflake.Tests;

[Trait("Tier", "Fast")]
public sealed class SnowflakeWave3Tests
{
    private const int TestLayerId = 10;
    private static readonly IReadOnlyList<string> _attributeColumns = ["NAME", "CATEGORY"];
    private static readonly byte[] _pointWkb = [0x01, 0x01, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    [UnitTest]
    public void FromStorage_WithLayerDiscriminatorColumn_ThrowsArgumentException()
    {
        var storage = new FeatureStorageMapping(
            TableName: "SHARED_PARCELS",
            SchemaName: "PUBLIC",
            DatabaseName: "ANALYTICS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: SpatialConstants.DefaultSrid,
            LayerDiscriminatorColumn: "layer_id",
            LayerDiscriminatorValue: TestLayerId);

        var ex = Assert.Throws<ArgumentException>(() => SnowflakeLayerMapping.FromStorage(TestLayerId, storage));

        Assert.Contains("layer_id", ex.Message, StringComparison.Ordinal);
        Assert.Contains("shared-table discriminator", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_InactiveBoundConnection_FailsClosedWithoutAmbientFallback()
    {
        var factory = new SnowflakeConnectionFactory(
            Options.Create(new SnowflakeOptions { ConnectionString = "account=ambient;user=ambient;" }));
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Snowflake,
            IsActive = false,
            IsEncrypted = false,
            ConnectionString = "account=bound;user=bound;"
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new SnowflakeConnectionTarget(connection), CancellationToken.None));

        Assert.Contains("inactive", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_EncryptedOrSecretRefWithoutResolver_FailsClosed()
    {
        var factory = new SnowflakeConnectionFactory(
            Options.Create(new SnowflakeOptions { ConnectionString = "account=ambient;user=ambient;" }),
            connectionResolver: null);

        var encrypted = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Snowflake,
            IsActive = true,
            IsEncrypted = true,
            EncryptedConnectionString = [1, 2, 3]
        };
        var secretRef = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Snowflake,
            IsActive = true,
            SecretRef = "secrets/snowflake-prod"
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new SnowflakeConnectionTarget(encrypted), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new SnowflakeConnectionTarget(secretRef), CancellationToken.None));
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_ResolverReturnsEmpty_FailsClosed()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(string.Empty));
        var factory = new SnowflakeConnectionFactory(
            Options.Create(new SnowflakeOptions { ConnectionString = "account=ambient;user=ambient;" }),
            resolver);
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Snowflake,
            IsActive = true,
            IsEncrypted = true
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(new SnowflakeConnectionTarget(connection), CancellationToken.None));
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_MissingBoundConnectionId_FailsClosed()
    {
        var factory = new SnowflakeConnectionFactory(
            Options.Create(new SnowflakeOptions { ConnectionString = "account=ambient;user=ambient;" }));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.ResolveConnectionStringAsync(
                new SnowflakeConnectionTarget(Connection: null, RequiredConnectionId: "deleted-conn-1"),
                CancellationToken.None));

        var ambient = await factory.ResolveConnectionStringAsync(
            new SnowflakeConnectionTarget(Connection: null, RequiredConnectionId: null),
            CancellationToken.None);
        Assert.Equal("account=ambient;user=ambient;", ambient);
    }

    [UnitTest]
    public async Task SnowflakeFeatureStore_MissingBoundConnection_RefusesAmbientFallback()
    {
        var options = Options.Create(new SnowflakeOptions { ConnectionString = "account=ambient;user=ambient;" });
        var factory = new SnowflakeConnectionFactory(options);
        var dataAccess = new SnowflakeFeatureDataAccess(factory, options, NullLogger<SnowflakeFeatureDataAccess>.Instance);
        var provider = new SnowflakeFeatureStore(dataAccess, new LayerReadSecurityResolver(null, null, null, null));

        var binding = CreateBinding(provider, geometryColumn: "SHAPE", connectionId: Guid.NewGuid().ToString("D"), connection: null);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => reader.CountAsync(TestLayerId, new FeatureQuery()));
        Assert.Contains("Snowflake", ex.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void FromStorage_GeographyWithOmittedSrid_DefaultsTo4326AndEnforcesSridGuards()
    {
        var storage = new FeatureStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            DatabaseName: "ANALYTICS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: null);

        var mapping = SnowflakeLayerMapping.FromStorage(TestLayerId, storage);

        Assert.Equal(SnowflakeGeometryColumnType.Geography, mapping.GeometryColumnType);
        Assert.Equal(SpatialConstants.DefaultSrid, mapping.Srid);

        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(
            mapping, new FeatureQuery { OutputSrid = 3857 }, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { SpatialFilter = SpatialFilter.Create(_pointWkb, SpatialRelationship.Intersects, srid: 3857) },
            _attributeColumns));
    }

    [UnitTest]
    public void FromStorage_GeographyWithNon4326Srid_ThrowsArgumentException()
    {
        var storage = new FeatureStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            DatabaseName: "ANALYTICS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: 3857);

        Assert.Throws<ArgumentException>(() => SnowflakeLayerMapping.FromStorage(TestLayerId, storage));
    }

    [UnitTest]
    public void BuildSelectQuery_GeometryWithoutSrid_RejectsExplicitOutputSridAndFilterSrid()
    {
        var storage = new FeatureStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            DatabaseName: "ANALYTICS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: null,
            ProviderOptions: new Dictionary<string, string> { [SnowflakeProviderOptions.GeometryType] = "geometry" });
        var mapping = SnowflakeLayerMapping.FromStorage(TestLayerId, storage);

        Assert.Null(mapping.Srid);
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(
            mapping, new FeatureQuery { OutputSrid = 3857 }, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { SpatialFilter = SpatialFilter.Create(_pointWkb, SpatialRelationship.Intersects, srid: 3857) },
            _attributeColumns));
    }

    [UnitTest]
    public async Task ExecuteExtentAsync_GeographyWithOmittedSrid_ReturnsSrid4326()
    {
        var storage = new FeatureStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            DatabaseName: "ANALYTICS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: null);
        var mapping = SnowflakeLayerMapping.FromStorage(TestLayerId, storage);
        var fakeFactory = new FakeSnowflakeConnectionFactory(scalarResult: 0L, extentRow: (-122.5, 37.7, -122.3, 37.9));
        var dataAccess = new SnowflakeFeatureDataAccess(
            fakeFactory,
            Options.Create(new SnowflakeOptions()),
            NullLogger<SnowflakeFeatureDataAccess>.Instance);

        var extentSql = SnowflakeFeatureQueryBuilder.BuildExtentQuery(mapping, query: null);
        var extent = await dataAccess.ExecuteExtentAsync(mapping, extentSql, default, CancellationToken.None);

        Assert.NotNull(extent);
        Assert.Equal(SpatialConstants.DefaultSrid, extent.Value.SpatialReference);
    }

    [UnitTest]
    public async Task GetEstimatesAsync_NonSpatialTable_ReturnsCountAndNullExtentWithoutOpeningSecondConnection()
    {
        var fakeFactory = new FakeSnowflakeConnectionFactory(scalarResult: 42L, extentRow: null);
        var dataAccess = new SnowflakeFeatureDataAccess(
            fakeFactory,
            Options.Create(new SnowflakeOptions()),
            NullLogger<SnowflakeFeatureDataAccess>.Instance);
        var provider = new SnowflakeFeatureStore(dataAccess, new LayerReadSecurityResolver(null, null, null, null));

        var binding = CreateBinding(provider, geometryColumn: null, connectionId: null, connection: null);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var estimate = await reader.GetEstimatesAsync(TestLayerId);

        Assert.Equal(42L, estimate.EstimatedCount);
        Assert.Null(estimate.Extent);
        Assert.Equal(1, fakeFactory.OpenCalls);
    }

    [UnitTest]
    public void BuildQueries_DistinctTrue_ThrowsNotSupportedAcrossAllBuilders()
    {
        var mapping = CreateSpatialMapping();
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("CATEGORY"),
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "OBJECTID",
                OutStatisticFieldName = "N"
            })
        };

        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildStatistics(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildH3AggregationQuery(
            mapping, query, new H3AggregationQuery { Resolution = 6 }));
    }

    [UnitTest]
    public void BuildQueries_NonDefaultVersionContext_ThrowsNotSupportedAcrossAllBuilders()
    {
        var mapping = CreateSpatialMapping();
        var nonDefault = new FeatureQuery
        {
            VersionContext = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "branch-a" },
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "OBJECTID",
                OutStatisticFieldName = "N"
            })
        };

        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildCountQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildObjectIdsQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildExtentQuery(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildStatistics(mapping, nonDefault, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildH3AggregationQuery(
            mapping, nonDefault, new H3AggregationQuery { Resolution = 6 }));

        var defaultVersion = new FeatureQuery { VersionContext = VersionContext.Default };
        var select = SnowflakeFeatureQueryBuilder.BuildSelectQuery(mapping, defaultVersion, _attributeColumns);
        Assert.Contains("SELECT ", select.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task QueryAsync_NegativeLimit_ReturnsEmptyPageWithoutThrowing()
    {
        var fakeFactory = new FakeSnowflakeConnectionFactory(scalarResult: 0L, extentRow: null);
        var dataAccess = new SnowflakeFeatureDataAccess(
            fakeFactory,
            Options.Create(new SnowflakeOptions()),
            NullLogger<SnowflakeFeatureDataAccess>.Instance);
        var provider = new SnowflakeFeatureStore(dataAccess, new LayerReadSecurityResolver(null, null, null, null));

        var binding = CreateBinding(provider, geometryColumn: "SHAPE", connectionId: null, connection: null);
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var result = await reader.QueryAsync(TestLayerId, new FeatureQuery { Limit = -5 });

        Assert.Empty(result.Items);
        Assert.False(result.HasMoreResults);
        Assert.Equal(0L, result.TotalCount);
    }

    [UnitTest]
    public void FromStorage_InvalidCatalogNameFallback_ThrowsArgumentException()
    {
        var storage = new FeatureStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            CatalogName: "BAD; DROP TABLE x",
            DatabaseName: null,
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: SpatialConstants.DefaultSrid);

        Assert.Throws<ArgumentException>(() => SnowflakeLayerMapping.FromStorage(TestLayerId, storage));
    }

    [UnitTest]
    public void FromStorage_WhitespaceDatabaseName_FallsBackToCatalogName()
    {
        var storage = new FeatureStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            CatalogName: "ANALYTICS",
            DatabaseName: "   ",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: SpatialConstants.DefaultSrid);

        var mapping = SnowflakeLayerMapping.FromStorage(TestLayerId, storage);

        Assert.Equal("ANALYTICS", mapping.DatabaseName);
        Assert.Equal("\"ANALYTICS\".\"PUBLIC\".\"PARCELS\"", mapping.QuotedTableReference);
    }

    private static SnowflakeLayerMapping CreateSpatialMapping()
        => SnowflakeLayerMapping.FromStorage(
            TestLayerId,
            new FeatureStorageMapping(
                TableName: "PARCELS",
                SchemaName: "PUBLIC",
                DatabaseName: "ANALYTICS",
                PrimaryKeyColumn: "OBJECTID",
                GeometryColumn: "SHAPE",
                StorageSrid: SpatialConstants.DefaultSrid));

    private static FeatureProviderBinding CreateBinding(
        IFeatureDataProvider provider,
        string? geometryColumn,
        string? connectionId,
        DataConnection? connection)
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
                Type = MetadataV2FieldType.Geography,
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
            Locator = "ANALYTICS.PUBLIC.PARCELS",
            StorageLayerId = TestLayerId
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "Parcels" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = storageBinding.Metadata.Id,
            Identifier = new MetadataV2LayerIdentifier { Value = "10", IsNumeric = true }
        };
        var mapping = new FeatureStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            DatabaseName: "ANALYTICS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: geometryColumn,
            StorageSrid: geometryColumn is null ? null : SpatialConstants.DefaultSrid);

        return new FeatureProviderBinding(service, resource, publication, storageBinding, mapping, TestLayerId, provider, connection);
    }

    private sealed class FakeSnowflakeConnectionFactory(long scalarResult, (double MinX, double MinY, double MaxX, double MaxY)? extentRow)
        : ISnowflakeConnectionFactory
    {
        public int OpenCalls { get; private set; }

        public Task<DbConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            OpenCalls++;
            return Task.FromResult<DbConnection>(new FakeDbConnection(scalarResult, extentRow));
        }

        public Task<DbConnection> OpenAsync(SnowflakeConnectionTarget target, CancellationToken cancellationToken)
            => OpenAsync(target.Connection, cancellationToken);
    }

    private sealed class FakeDbConnection(long scalarResult, (double MinX, double MinY, double MaxX, double MaxY)? extentRow) : DbConnection
    {
        private string _connectionString = string.Empty;
        [AllowNull]
        public override string ConnectionString { get => _connectionString; set => _connectionString = value ?? string.Empty; }
        public override string Database => "ANALYTICS";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new FakeDbCommand(this, scalarResult, extentRow);
    }

    private sealed class FakeDbCommand(
        DbConnection connection,
        long scalarResult,
        (double MinX, double MinY, double MaxX, double MaxY)? extentRow) : DbCommand
    {
        private string _commandText = string.Empty;
        [AllowNull]
        public override string CommandText { get => _commandText; set => _commandText = value ?? string.Empty; }
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection { get; } = new FakeDbParameterCollection();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => scalarResult;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => new FakeExtentDataReader(extentRow);
    }

    private sealed class FakeDbParameterCollection : DbParameterCollection
    {
        public override int Count => 0;
        public override object SyncRoot => this;
        public override int Add(object value) => throw new NotSupportedException();
        public override void AddRange(Array values) => throw new NotSupportedException();
        public override void Clear() { }
        public override bool Contains(object value) => false;
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) { }
        public override IEnumerator GetEnumerator() => Array.Empty<DbParameter>().GetEnumerator();
        public override int IndexOf(object value) => -1;
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => throw new NotSupportedException();
        public override void Remove(object value) { }
        public override void RemoveAt(int index) { }
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => throw new NotSupportedException();
        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        protected override void SetParameter(int index, DbParameter value) => throw new NotSupportedException();
        protected override void SetParameter(string parameterName, DbParameter value) => throw new NotSupportedException();
    }

    private sealed class FakeExtentDataReader((double MinX, double MinY, double MaxX, double MaxY)? row) : DbDataReader
    {
        private bool _read;
        private readonly double[] _values = row is { } r ? [r.MinX, r.MinY, r.MaxX, r.MaxY] : [];

        public override int FieldCount => 4;
        public override bool HasRows => row.HasValue;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => _values[ordinal];
        public override object this[string name] => throw new NotSupportedException();
        public override bool Read()
        {
            if (_read || !row.HasValue)
            {
                return false;
            }

            _read = true;
            return true;
        }
        public override bool IsDBNull(int ordinal) => false;
        public override object GetValue(int ordinal) => _values[ordinal];
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => "DOUBLE";
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => _values[ordinal];
        public override Type GetFieldType(int ordinal) => typeof(double);
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetName(int ordinal) => ordinal switch { 0 => "min_x", 1 => "min_y", 2 => "max_x", _ => "max_y" };
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override string GetString(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override bool NextResult() => false;
        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
    }
}

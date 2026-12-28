// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Snowflake.Features.FeatureStore;
using Honua.Db.Snowflake.Features.FeatureStore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Snowflake.Data.Client;

namespace Honua.Db.Snowflake.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SnowflakeMaskedFieldsAndParityTests
{
    private const int TestLayerId = 12;
    private static readonly IReadOnlyList<string> _attributeColumns = ["NAME", "CATEGORY", "SECRET"];

    private static SnowflakeLayerMapping BuildMapping()
        => SnowflakeLayerMapping.FromStorage(
            TestLayerId,
            new LayerStorageMapping(
                TableName: "PARCELS",
                SchemaName: "PUBLIC",
                CatalogName: null,
                DatabaseName: "ANALYTICS",
                PrimaryKeyColumn: "OBJECTID",
                GeometryColumn: "SHAPE",
                StorageSrid: SpatialConstants.DefaultSrid,
                ProviderOptions: new Dictionary<string, string>
                {
                    [SnowflakeProviderOptions.GeometryType] = "geography"
                }));

    [Fact]
    public void BuildQueries_EnforcedMaskedFields_ThrowsNotSupportedAcrossAllBuilders()
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ["SECRET"],
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "OBJECTID",
                OutStatisticFieldName = "TOTAL"
            })
        };
        var mapping = BuildMapping();

        var ex = Assert.Throws<NotSupportedException>(
            () => SnowflakeFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains("EnforcedMaskedFields", ex.Message, StringComparison.Ordinal);

        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildStatistics(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildH3AggregationQuery(
            mapping, query, new H3AggregationQuery { Resolution = 6 }));
    }

    [Fact]
    public void BuildSelectQuery_EmptyEnforcedMaskedFields_IsAllowed()
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ImmutableArray<string>.Empty
        };

        var result = SnowflakeFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT \"OBJECTID\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildH3AggregationQuery_KRingWithMaxCells_EmitsDeterministicOrderByBeforeLimit()
    {
        var result = SnowflakeFeatureQueryBuilder.BuildH3AggregationQuery(
            BuildMapping(),
            new FeatureQuery(),
            new H3AggregationQuery
            {
                Resolution = 7,
                KRingDistance = 1,
                MaxCells = 50
            });

        Assert.Contains("GROUP BY k.VALUE::VARCHAR ORDER BY k.VALUE::VARCHAR LIMIT 50", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryAsync_LimitZeroOnNonEmptyTable_ReportsExactTotalCountAndHasMore()
    {
        var factory = new LimitZeroProbeConnectionFactory(totalRows: 5L);
        var dataAccess = new SnowflakeFeatureDataAccess(
            factory,
            Options.Create(new SnowflakeOptions()),
            NullLogger<SnowflakeFeatureDataAccess>.Instance);
        var provider = new SnowflakeFeatureStore(dataAccess, new LayerReadSecurityResolver(null, null, null, null));
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(CreateBinding(provider));

        var result = await reader.QueryAsync(TestLayerId, new FeatureQuery { Limit = 0 });

        Assert.Empty(result.Items);
        Assert.Equal(5L, result.TotalCount);
        Assert.True(result.HasMoreResults);
        Assert.Contains(factory.ExecutedSql, sql => sql.Contains("LIMIT 1", StringComparison.Ordinal));
        Assert.Contains(factory.ExecutedSql, sql => sql.Contains("SELECT COUNT(*)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QueryAsync_LimitZeroWithNegativeOffset_ClampsOffsetAndReportsExactCount()
    {
        var factory = new LimitZeroProbeConnectionFactory(totalRows: 3L);
        var dataAccess = new SnowflakeFeatureDataAccess(
            factory,
            Options.Create(new SnowflakeOptions()),
            NullLogger<SnowflakeFeatureDataAccess>.Instance);
        var provider = new SnowflakeFeatureStore(dataAccess, new LayerReadSecurityResolver(null, null, null, null));
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(CreateBinding(provider));

        var result = await reader.QueryAsync(TestLayerId, new FeatureQuery { Limit = 0, Offset = -10 });

        Assert.Empty(result.Items);
        Assert.Equal(3L, result.TotalCount);
        Assert.True(result.HasMoreResults);
    }

    [Fact]
    public void WrapException_ClassifiesTimeoutsAsTimeoutException()
    {
        var direct = SnowflakeFeatureDataAccess.WrapException(TestLayerId, "select", new TimeoutException("timed out"));
        var nested = SnowflakeFeatureDataAccess.WrapException(
            TestLayerId,
            "select",
            new FakeDbException("transport error", new TimeoutException("socket timeout")));
        var sfTimeout = SnowflakeFeatureDataAccess.WrapException(
            TestLayerId,
            "select",
            new SnowflakeDbException("57014", 270007, "execution timeout", "query-1"));
        var sfServerTimeout = SnowflakeFeatureDataAccess.WrapException(
            TestLayerId,
            "count",
            new SnowflakeDbException("57014", 604, "statement timeout", "query-2"));
        var other = SnowflakeFeatureDataAccess.WrapException(
            TestLayerId,
            "select",
            new FakeDbException("compilation error"));

        Assert.IsType<TimeoutException>(direct);
        Assert.IsType<TimeoutException>(nested);
        Assert.IsType<TimeoutException>(sfTimeout);
        Assert.IsType<TimeoutException>(sfServerTimeout);
        Assert.IsType<InvalidOperationException>(other);
    }

    private static FeatureProviderBinding CreateBinding(SnowflakeFeatureStore provider)
    {
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "Parcels" } };
        var resource = CreateTestResource();
        var storageBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-1", Name = "bind-1" },
            ResourceId = resource.Metadata.Id,
            ConnectionId = null,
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
            Identifier = new MetadataV2LayerIdentifier { Value = "12", IsNumeric = true }
        };
        var mapping = new FeatureStorageMapping(
            TableName: "PARCELS",
            SchemaName: "PUBLIC",
            DatabaseName: "ANALYTICS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: null,
            StorageSrid: null);
        return new FeatureProviderBinding(service, resource, publication, storageBinding, mapping, TestLayerId, provider, null);
    }

    private static MetadataV2Object CreateTestResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "Parcels" },
        Type = MetadataV2ObjectType.FeatureDataset,
        StorageBindingIds = ["bind-1"],
        SchemaFields =
        [
            new MetadataV2Field { Name = "OBJECTID", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "NAME", Type = MetadataV2FieldType.String }
        ]
    };

    private sealed class FakeDbException : DbException
    {
        public FakeDbException(string message) : base(message)
        {
        }

        public FakeDbException(string message, Exception inner) : base(message, inner)
        {
        }
    }

    private sealed class LimitZeroProbeConnectionFactory(long totalRows) : ISnowflakeConnectionFactory
    {
        public List<string> ExecutedSql { get; } = [];

        public Task<DbConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
            => Task.FromResult<DbConnection>(new FakeConnection(totalRows, ExecutedSql));

        public Task<DbConnection> OpenAsync(SnowflakeConnectionTarget target, CancellationToken cancellationToken)
            => Task.FromResult<DbConnection>(new FakeConnection(totalRows, ExecutedSql));
    }

    private sealed class FakeConnection(long totalRows, List<string> executedSql) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "ANALYTICS";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new FakeCommand(totalRows, executedSql);
    }

    private sealed class FakeCommand(long totalRows, List<string> executedSql) : DbCommand
    {
        private readonly FakeParameterCollection _parameters = new();
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar()
        {
            executedSql.Add(CommandText);
            return totalRows;
        }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new FakeParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            executedSql.Add(CommandText);
            var table = new DataTable();
            table.Columns.Add("__objectid", typeof(long));
            table.Columns.Add("__geometry", typeof(object));
            table.Columns.Add("NAME", typeof(string));
            if (totalRows > 0)
            {
                table.Rows.Add(1L, DBNull.Value, "Parcel A");
            }

            return table.CreateDataReader();
        }
    }

    private sealed class FakeParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class FakeParameterCollection : DbParameterCollection
    {
        private readonly List<object> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => this;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) _items.Add(v!); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) { }
        public override IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];
        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => throw new NotSupportedException();
    }
}

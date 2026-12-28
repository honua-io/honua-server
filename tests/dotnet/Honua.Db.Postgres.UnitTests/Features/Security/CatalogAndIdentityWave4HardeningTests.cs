// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Share.Domain;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.Security;
using Honua.Db.Postgres.Features.Share;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Honua.Db.Postgres.Tests.Features.Security;

[Trait("Tier", "Fast")]
public sealed class CatalogAndIdentityWave4HardeningTests
{
    [Fact]
    public async Task PostgresSecureConnectionRegistry_UpdateConnectionAsync_RetiresCachedPool()
    {
        var connectionId = Guid.NewGuid();
        var model = DataConnection.CreateWithSecretReference(
            name: "primary-gis",
            host: "db.example.com",
            port: 5432,
            databaseName: "gis",
            username: "app",
            secretRef: "env:DB_CONN",
            secretType: "environment",
            createdBy: "admin");
        model.ConnectionId = connectionId;
        model.HealthStatus = ConnectionHealthStatus.Warning;

        var provider = new RecordingPrimaryProvider(model.Name);
        var config = new ConfigurationBuilder().Build();
        using var cache = new SecureConnectionDataSourceCache(config);
        const string connStr = "Host=localhost;Database=unused;Username=test;Password=test";
        using var named = cache.Acquire(model.Name, connStr);
        using var bound = cache.Acquire("bound-id:" + connectionId.ToString("D"), connStr, preservePrimarySchema: false);
        named.Dispose();
        bound.Dispose();

        var registry = new PostgresSecureConnectionRegistry(
            provider, NullLogger<PostgresSecureConnectionRegistry>.Instance, cache);

        await registry.UpdateConnectionAsync(model);

        provider.LastCommandText.Should().Contain("RETURNING name");
        provider.LastParameters["@health_status"].Should().Be("unhealthy");
        using var replacement = cache.Acquire(model.Name, connStr);
        replacement.DataSource.Should().NotBeSameAs(named.DataSource);
    }

    [Fact]
    public void PostgresSecureConnectionRegistry_ReadDataConnection_NullHealthStatus_DefaultsToUnknown()
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var reader = CreateConnectionReaderSubstitute(id, now);

        var parsed = PostgresSecureConnectionRegistry.ReadDataConnection(reader);

        parsed.HealthStatus.Should().Be(ConnectionHealthStatus.Unknown);
        parsed.ConnectionId.Should().Be(id);
    }

    [Fact]
    public async Task PostgresSecureConnectionRegistry_UpdateHealthStatusAsync_Warning_MapsToCheckConstraintValue()
    {
        var provider = new RecordingPrimaryProvider(1);
        using var cache = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        var registry = new PostgresSecureConnectionRegistry(
            provider, NullLogger<PostgresSecureConnectionRegistry>.Instance, cache);

        var updated = await registry.UpdateHealthStatusAsync(Guid.NewGuid(), ConnectionHealthStatus.Warning);

        updated.Should().BeTrue();
        provider.LastParameters["@health_status"].Should().Be("unhealthy");
    }

    [Theory]
    [InlineData("not-base64!!!")]
    [InlineData("dGhpcy1pcy1ub3QtYS1jdXJzb3I=")]
    public async Task PostgresShareExportStore_ListDefinitionsAndRuns_MalformedCursor_ThrowsArgumentException(string cursor)
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var store = new PostgresShareExportStore(provider);

        var listDefs = () => store.ListDefinitionsAsync(new ShareExportDefinitionQuery { Cursor = cursor });
        var listRuns = () => store.ListRunsAsync("export-1", cursor, 10);

        await listDefs.Should().ThrowAsync<ArgumentException>();
        await listRuns.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task PostgresAuditLog_InternalCancellation_WhenCallerNotCancelled_IsDropped()
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<DbConnection>(new OperationCanceledException("internal timeout")));
        var log = new PostgresAuditLog(provider, NullLogger<PostgresAuditLog>.Instance);
        var auditEvent = BuildAuditEvent("corr-1");

        var single = await log.RecordAsync(auditEvent, CancellationToken.None);
        var batch = () => log.RecordBatchAsync([auditEvent], CancellationToken.None);

        single.Should().BeNull();
        await batch.Should().NotThrowAsync();
    }

    [Fact]
    public async Task PostgresAuditLog_CallerCancelled_RethrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<DbConnection>(new OperationCanceledException(cts.Token)));
        var log = new PostgresAuditLog(provider, NullLogger<PostgresAuditLog>.Instance);

        var act = () => log.RecordAsync(BuildAuditEvent("corr-2"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void PostgresMigrationCatalogWriter_ExistingRelationshipRowMatches_ComparesKeysIgnoringCase()
    {
        var request = new MigrationRelationshipApplyRequest
        {
            SourceRelationshipId = "rel-1",
            GeoServicesRelationshipId = 7,
            Name = "parcels_owners",
            OriginLayerId = 1,
            RelatedLayerId = 2,
            OriginKeyField = "OwnerId",
            DestinationKeyField = "Id",
            Role = "origin",
            Cardinality = "1:N",
            Composite = true
        };

        var matches = PostgresMigrationCatalogWriter.ExistingRelationshipRowMatches(
            (2, "esriRelRoleOrigin", "ownerid", "ID", "parcels_owners"),
            request);
        var mismatches = PostgresMigrationCatalogWriter.ExistingRelationshipRowMatches(
            (2, "esriRelRoleOrigin", "other_key", "ID", "parcels_owners"),
            request);

        matches.Should().BeTrue();
        mismatches.Should().BeFalse();
    }

    [Fact]
    public void MetadataV2CompatSnapshotSql_DerivesRasterLocatorFromPlaceholder()
    {
        var sql = MetadataV2CompatSnapshotSql.BuildDocumentFromV1Catalog;

        sql.Should().NotContain("'honua.raster_data'");
        sql.Should().Contain(MetadataV2CompatSnapshotSql.CatalogSchemaPlaceholder);
        sql.Should().Contain(".raster_data");
    }

    private static AuditEvent BuildAuditEvent(string correlationId) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        EventType = AuditEventType.AdminAction,
        Actor = "tester",
        ActorType = AuditActorType.UserId,
        ResourceType = "layer",
        Action = "read",
        Outcome = AuditOutcome.Success,
        CorrelationId = correlationId
    };

    private static DbDataReader CreateConnectionReaderSubstitute(Guid id, DateTime timestamp)
    {
        object?[] values =
        [
            id, "primary-gis", null, "db.example.com", 5432, "gis", "app", "postgres",
            true, "require", null, 1, "env:DB_CONN", "environment", timestamp, timestamp,
            "admin", true, null, DBNull.Value
        ];
        var reader = Substitute.For<DbDataReader>();
        reader.FieldCount.Returns(values.Length);
        reader.IsDBNull(Arg.Any<int>()).Returns(call => values[call.Arg<int>()] is null or DBNull);
        reader.GetGuid(Arg.Any<int>()).Returns(call => (Guid)values[call.Arg<int>()]!);
        reader.GetString(Arg.Any<int>()).Returns(call => (string)values[call.Arg<int>()]!);
        reader.GetInt32(Arg.Any<int>()).Returns(call => (int)values[call.Arg<int>()]!);
        reader.GetBoolean(Arg.Any<int>()).Returns(call => (bool)values[call.Arg<int>()]!);
        reader.GetDateTime(Arg.Any<int>()).Returns(call => (DateTime)values[call.Arg<int>()]!);
        reader.GetValue(Arg.Any<int>()).Returns(call => values[call.Arg<int>()] ?? DBNull.Value);
        return reader;
    }

    private sealed class RecordingPrimaryProvider(object? scalarResult) : IPrimaryDatabaseConnectionProvider
    {
        public string? LastCommandText { get; private set; }
        public Dictionary<string, object?> LastParameters { get; } = new(StringComparer.Ordinal);
        public string GetConnectionString() => "Host=localhost;Database=test;";
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DbConnection>(new RecordingDbConnection(this, scalarResult));
        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default) => operation();

        private void Record(string text, DbParameterCollection parameters)
        {
            LastCommandText = text;
            LastParameters.Clear();
            foreach (DbParameter parameter in parameters)
            {
                LastParameters[parameter.ParameterName] = parameter.Value;
            }
        }

        private sealed class RecordingDbConnection(RecordingPrimaryProvider owner, object? scalarResult) : DbConnection
        {
            [System.Diagnostics.CodeAnalysis.AllowNull]
            public override string ConnectionString { get; set; } = "Host=localhost;Database=test;";
            public override string Database => "test";
            public override string DataSource => "localhost";
            public override string ServerVersion => "16.0";
            public override ConnectionState State => ConnectionState.Open;
            public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
            public override void Close() { }
            public override void Open() { }
            protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => new RecordingDbCommand(owner, scalarResult);
        }

        private sealed class RecordingDbCommand(RecordingPrimaryProvider owner, object? scalarResult) : DbCommand
        {
            private readonly RecordingParameterCollection _parameters = new();
            [System.Diagnostics.CodeAnalysis.AllowNull]
            public override string CommandText { get; set; } = string.Empty;
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; } = CommandType.Text;
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get; set; }
            protected override DbParameterCollection DbParameterCollection => _parameters;
            protected override DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override int ExecuteNonQuery() { owner.Record(CommandText, _parameters); return 1; }
            public override object? ExecuteScalar() { owner.Record(CommandText, _parameters); return scalarResult; }
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => new NpgsqlParameter();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
        }

        private sealed class RecordingParameterCollection : DbParameterCollection
        {
            private readonly List<DbParameter> _items = [];
            public override int Count => _items.Count;
            public override object SyncRoot => _items;
            public override int Add(object value) { _items.Add((DbParameter)value); return _items.Count - 1; }
            public override void AddRange(Array values) { foreach (var v in values) _items.Add((DbParameter)v!); }
            public override void Clear() => _items.Clear();
            public override bool Contains(object value) => _items.Contains((DbParameter)value);
            public override bool Contains(string value) => _items.Any(p => p.ParameterName == value);
            public override void CopyTo(Array array, int index) => ((System.Collections.ICollection)_items).CopyTo(array, index);
            public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
            public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);
            public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName == parameterName);
            public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
            public override void Remove(object value) => _items.Remove((DbParameter)value);
            public override void RemoveAt(int index) => _items.RemoveAt(index);
            public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));
            protected override DbParameter GetParameter(int index) => _items[index];
            protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];
            protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
            protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
        }
    }
}

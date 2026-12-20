// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.MySql.Features.FeatureStore;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.Db.MySql.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.MySql.Tests;

[Trait("Tier", "Fast")]
public sealed class MySqlWave21Tests
{
    private const int TestLayerId = 1;

    private static MySqlLayerMappingRegistry CreateRegistry()
        => new([
            new MySqlLayerMapping
            {
                LayerId = TestLayerId,
                TableName = "parcels",
                GeometryColumn = "geom",
                PrimaryKeyColumn = "id",
                Srid = 4326,
                AttributeColumns = ["name"],
                GeometryType = GeometryType.Point,
            }
        ]);

    [UnitTest]
    public void HasMoreAfterPage_OffsetNearIntMax_DoesNotOverflow()
    {
        Assert.False(MySqlFeatureStore.HasMoreAfterPage(totalCount: int.MaxValue, requestedOffset: int.MaxValue - 1, pageCount: 2));
    }

    [UnitTest]
    public void HasMoreAfterPage_NegativeOffset_ClampsToZero()
    {
        Assert.False(MySqlFeatureStore.HasMoreAfterPage(totalCount: 2, requestedOffset: -5, pageCount: 2));
        Assert.True(MySqlFeatureStore.HasMoreAfterPage(totalCount: 3, requestedOffset: -5, pageCount: 2));
    }

    [UnitTest]
    public void TryComputeNextOffset_OverflowAndNegative_HandledSafely()
    {
        Assert.Null(MySqlFeatureStore.TryComputeNextOffset(int.MaxValue, emitted: 1));
        Assert.Equal(2, MySqlFeatureStore.TryComputeNextOffset(-5, emitted: 2));
    }

    [UnitTest]
    public void ReadBoundedStream_ExceedsLimit_ThrowsInvalidOperationException()
    {
        using var stream = new MemoryStream(new byte[32]);

        Assert.Throws<InvalidOperationException>(() => MySqlFeatureDataAccess.ReadBoundedStream(stream, maxBytes: 16));
    }

    [UnitTest]
    public void ReadBoundedStream_WithinLimit_CopiesBytes()
    {
        var payload = new byte[] { 10, 20, 30 };
        using var stream = new MemoryStream(payload);

        Assert.Equal(payload, MySqlFeatureDataAccess.ReadBoundedStream(stream, maxBytes: 16));
    }

    [UnitTest]
    public async Task GetExtentAsync_NullMinY_ReturnsNullInsteadOfThrowing()
    {
        var provider = new FakeConnectionProvider(new FakeDbConnection([[1.0, DBNull.Value, 3.0, 4.0]]));
        var dataAccess = new MySqlFeatureDataAccess(provider, CreateRegistry(), null, NullLogger<MySqlFeatureDataAccess>.Instance);

        var extent = await dataAccess.GetExtentAsync(TestLayerId, new ParameterizedQuery("SELECT 1", []), new FeatureQuery(), CancellationToken.None);

        Assert.Null(extent);
    }

    [UnitTest]
    public async Task ExecuteCountQueryAsync_DbException_DoesNotLeakExceptionMessageToActivity()
    {
        Activity? captured = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Honua.MySql.FeatureDataAccess",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured = activity,
        };
        ActivitySource.AddActivityListener(listener);

        var provider = new FakeConnectionProvider(new FakeDbConnection([], new TestDbException("secret-sql-token")));
        var dataAccess = new MySqlFeatureDataAccess(provider, CreateRegistry(), null, NullLogger<MySqlFeatureDataAccess>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => dataAccess.ExecuteCountQueryAsync(new ParameterizedQuery("SELECT COUNT(*)", []), new FeatureQuery(), TestLayerId, CancellationToken.None));

        Assert.NotNull(captured);
        Assert.Equal(ActivityStatusCode.Error, captured!.Status);
        Assert.True(string.IsNullOrEmpty(captured.StatusDescription));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void BuildConnectionString_InvalidPort_ThrowsArgumentOutOfRangeException(int port)
    {
        var driver = new MySqlConnectionDriver(NullLogger<MySqlConnectionDriver>.Instance);
        var target = new ConnectionTarget("db.example.com", port, "gis", "reader", "pw", CoreSslMode.Require);

        Assert.Throws<ArgumentOutOfRangeException>(() => driver.BuildConnectionString(target));
    }

    private sealed class TestDbException(string message) : DbException(message);

    private sealed class FakeConnectionProvider(DbConnection connection) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => "fake";
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(connection);
        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(IsolationLevel isolationLevel = IsolationLevel.RepeatableRead, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default) => operation();
    }

    private sealed class FakeDbConnection(object[][] rows, Exception? throwOnExecute = null) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new FakeDbCommand(rows, throwOnExecute);
    }

    private sealed class FakeDbCommand(object[][] rows, Exception? throwOnExecute) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection { get; } = new FakeParameterCollection();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object? ExecuteScalar()
        {
            if (throwOnExecute is not null)
            {
                throw throwOnExecute;
            }
            return rows.Length > 0 && rows[0].Length > 0 ? rows[0][0] : null;
        }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new FakeParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            if (throwOnExecute is not null)
            {
                throw throwOnExecute;
            }
            return new FakeDbDataReader(rows);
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
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) _items.Add(v!); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) => _items.ToArray().CopyTo(array, index);
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => throw new NotSupportedException();
        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];
        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => throw new NotSupportedException();
    }

    private sealed class FakeDbDataReader(object[][] rows) : DbDataReader
    {
        private int _index = -1;
        public override int FieldCount => rows.Length > 0 ? rows[0].Length : 0;
        public override bool HasRows => rows.Length > 0;
        public override bool IsClosed => false;
        public override int Depth => 0;
        public override int RecordsAffected => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => throw new NotSupportedException();
        public override bool Read() => ++_index < rows.Length;
        public override bool NextResult() => false;
        public override bool IsDBNull(int ordinal) => rows[_index][ordinal] is DBNull or null;
        public override object GetValue(int ordinal) => rows[_index][ordinal];
        public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);
        public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => (char)GetValue(ordinal);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => string.Empty;
        public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);
        public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);
        public override double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override float GetFloat(int ordinal) => (float)GetValue(ordinal);
        public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
        public override short GetInt16(int ordinal) => (short)GetValue(ordinal);
        public override int GetInt32(int ordinal) => (int)GetValue(ordinal);
        public override long GetInt64(int ordinal) => (long)GetValue(ordinal);
        public override string GetName(int ordinal) => $"c{ordinal}";
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override string GetString(int ordinal) => (string)GetValue(ordinal);
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
    }
}

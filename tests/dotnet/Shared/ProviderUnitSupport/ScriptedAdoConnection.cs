// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Tests.ProviderUnitSupport;

internal sealed class ScriptedConnectionProvider(DbConnection connection) : IAdoNetDatabaseConnectionProvider
{
    public string GetConnectionString() => "scripted";

    public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(connection);

    public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();

    public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default) => operation();
}

// Answers every command with the same rows, or throws the configured exception on execution.
internal sealed class ScriptedDbConnection(object[][] rows, Exception? throwOnExecute = null) : DbConnection
{
    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;
    public override string Database => "scripted";
    public override string DataSource => "scripted";
    public override string ServerVersion => "1.0";
    public override ConnectionState State => ConnectionState.Open;
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    public override void Close() { }
    public override void Open() { }
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
    protected override DbCommand CreateDbCommand() => new ScriptedDbCommand(rows, throwOnExecute);
}

internal sealed class ScriptedDbCommand(object[][] rows, Exception? throwOnExecute) : DbCommand
{
    [AllowNull]
    public override string CommandText { get; set; } = string.Empty;
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection? DbConnection { get; set; }
    protected override DbParameterCollection DbParameterCollection { get; } = new ScriptedDbParameterCollection();
    protected override DbTransaction? DbTransaction { get; set; }
    public override void Cancel() { }
    public override int ExecuteNonQuery() => throw new NotSupportedException();
    public override void Prepare() { }
    protected override DbParameter CreateDbParameter() => new ScriptedDbParameter();

    public override object? ExecuteScalar()
    {
        ThrowIfScripted();
        return rows.Length > 0 && rows[0].Length > 0 ? rows[0][0] : null;
    }

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        ThrowIfScripted();
        return ToTable(rows).CreateDataReader();
    }

    private void ThrowIfScripted()
    {
        if (throwOnExecute is not null)
        {
            throw throwOnExecute;
        }
    }

    private static DataTable ToTable(object[][] rows)
    {
        var table = new DataTable();
        var columnCount = rows.Length > 0 ? rows[0].Length : 0;
        for (var column = 0; column < columnCount; column++)
        {
            table.Columns.Add($"c{column}", typeof(object));
        }

        foreach (var row in rows)
        {
            table.Rows.Add(row);
        }

        return table;
    }
}

internal sealed class ScriptedDbParameter : DbParameter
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

internal sealed class ScriptedDbParameterCollection : DbParameterCollection
{
    private readonly List<object> _items = [];
    public override int Count => _items.Count;
    public override object SyncRoot => _items;
    public override int Add(object value)
    {
        _items.Add(value);
        return _items.Count - 1;
    }

    public override void AddRange(Array values) => _items.AddRange(values.Cast<object>());
    public override void Clear() => _items.Clear();
    public override bool Contains(object value) => _items.Contains(value);
    public override bool Contains(string value) => false;
    public override void CopyTo(Array array, int index) => _items.ToArray().CopyTo(array, index);
    public override IEnumerator GetEnumerator() => _items.GetEnumerator();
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

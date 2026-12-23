// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Tests.Routing;

internal abstract class ScriptedRoutingSqlSession : IDatabaseSession
{
    public List<string> Sql { get; } = [];

    public List<IReadOnlyDictionary<string, object?>> BoundParameters { get; } = [];

    public string ConnectionString => "scripted";

    public bool IsTransactional => false;

    public TimeSpan? CommandTimeout { get; set; }

    public virtual Task<int> ExecuteAsync(string sql, object? parameters = null, CancellationToken cancellationToken = default)
    {
        Sql.Add(sql);
        return Task.FromResult(0);
    }

    public Task<T?> QuerySingleOrDefaultAsync<T>(string sql, object? parameters = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException(sql);

    public IAsyncEnumerable<T> QueryAsync<T>(string sql, object? parameters = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException(sql);

    public Task<T?> QuerySingleOrDefaultAsync<T>(
        string sql,
        Func<IDatabaseRow, T> rowMapper,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Sql.Add(sql);
        var rows = RowsFor(sql, parameters);
        return Task.FromResult<T?>(rows.Count == 0 ? default : rowMapper(new ScriptedRow(rows[0])));
    }

    public async IAsyncEnumerable<T> QueryAsync<T>(
        string sql,
        Func<IDatabaseRow, T> rowMapper,
        object? parameters = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Sql.Add(sql);
        if (parameters is IReadOnlyDictionary<string, object?> bound)
        {
            BoundParameters.Add(bound);
        }

        foreach (var values in RowsFor(sql, parameters))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return rowMapper(new ScriptedRow(values));
        }

        await Task.CompletedTask;
    }

    public virtual Task<IDatabaseSession> BeginTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected abstract List<object?[]> RowsFor(string sql, object? parameters);

    protected static object?[] SnappedVertexRow(IReadOnlyDictionary<string, object?> args)
    {
        var lon = Convert.ToDouble(args["lon"], System.Globalization.CultureInfo.InvariantCulture);
        var lat = Convert.ToDouble(args["lat"], System.Globalization.CultureInfo.InvariantCulture);
        return [VertexFor(lon, lat), 0d];
    }

    private static long VertexFor(double lon, double lat)
    {
        if (Math.Abs(lat) < 1e-9 && Math.Abs(lon - 0.01) < 1e-9)
        {
            return 2;
        }

        if (Math.Abs(lat - 0.02) < 1e-9 && Math.Abs(lon - 0.02) < 1e-9)
        {
            return 9;
        }

        return 1;
    }

    private sealed class ScriptedRow(object?[] values) : IDatabaseRow
    {
        public int FieldCount => values.Length;

        public bool IsNull(int ordinal) => values[ordinal] is null;

        public T GetFieldValue<T>(int ordinal) => (T)values[ordinal]!;

        public int GetOrdinal(string name) => throw new NotSupportedException(name);
    }
}

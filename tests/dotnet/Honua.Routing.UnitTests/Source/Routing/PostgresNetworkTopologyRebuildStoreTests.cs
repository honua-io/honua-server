// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Xunit;

namespace Honua.Server.Tests.Routing;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresNetworkTopologyRebuildStoreTests
{
    private const string DatasetId = "roads";
    private const long Generation = 3;
    private const long AttemptNumber = 2;
    private const string OperationId = "op-rebuild-42";
    private const long ExpectedSourceRevision = 42;
    private const long ExpectedRowVersion = 17;

    private static readonly DateTimeOffset Now = new(2026, 7, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CreateAttemptAsync_DistinctSourceRevisionAndRowVersion_PreservesBothWithoutSwapping()
    {
        var session = AttemptSessionProxy.Create(BuildAttemptColumnValues());
        var store = new PostgresNetworkTopologyRebuildStore(new SingleSessionFactory(session));

        var saved = await store.CreateAttemptAsync(
            DatasetId,
            Generation,
            expectedRowVersion: ExpectedRowVersion,
            expectedSourceRevision: ExpectedSourceRevision,
            OperationId);

        Assert.Equal(ExpectedSourceRevision, saved.ExpectedSourceRevision);
        Assert.Equal(ExpectedRowVersion, saved.ExpectedRowVersion);
        Assert.Equal(OperationId, saved.OperationId);
        Assert.Equal(NetworkTopologyRebuildAttemptState.Building, saved.State);
    }

    [Fact]
    public async Task GetAttemptAsync_DistinctSourceRevisionAndRowVersion_MapsColumnsWithoutSwapping()
    {
        var session = AttemptSessionProxy.Create(BuildAttemptColumnValues());
        var store = new PostgresNetworkTopologyRebuildStore(new SingleSessionFactory(session));

        var loaded = await store.GetAttemptAsync(DatasetId, Generation, AttemptNumber);

        Assert.NotNull(loaded);
        Assert.Equal(ExpectedSourceRevision, loaded.ExpectedSourceRevision);
        Assert.Equal(ExpectedRowVersion, loaded.ExpectedRowVersion);
    }

    [Fact]
    public async Task GetLatestAttemptAsync_DistinctSourceRevisionAndRowVersion_MapsColumnsWithoutSwapping()
    {
        var session = AttemptSessionProxy.Create(BuildAttemptColumnValues());
        var store = new PostgresNetworkTopologyRebuildStore(new SingleSessionFactory(session));

        var loaded = await store.GetLatestAttemptAsync(DatasetId, Generation);

        Assert.NotNull(loaded);
        Assert.Equal(ExpectedSourceRevision, loaded.ExpectedSourceRevision);
        Assert.Equal(ExpectedRowVersion, loaded.ExpectedRowVersion);
    }

    [Fact]
    public async Task ListExpiredLeasesAsync_DistinctSourceRevisionAndRowVersion_MapsColumnsWithoutSwapping()
    {
        var session = AttemptSessionProxy.Create(BuildAttemptColumnValues());
        var store = new PostgresNetworkTopologyRebuildStore(new SingleSessionFactory(session));

        var expired = await store.ListExpiredLeasesAsync(Now);

        var attempt = Assert.Single(expired);
        Assert.Equal(ExpectedSourceRevision, attempt.ExpectedSourceRevision);
        Assert.Equal(ExpectedRowVersion, attempt.ExpectedRowVersion);
    }

    [Fact]
    public async Task TryAcquireOrTakeoverLeaseAsync_DistinctSourceRevisionAndRowVersion_MapsColumnsWithoutSwapping()
    {
        var values = BuildAttemptColumnValues();
        values["owner_id"] = "worker-a";
        values["fencing_token"] = 1L;
        var session = AttemptSessionProxy.Create(values);
        var store = new PostgresNetworkTopologyRebuildStore(new SingleSessionFactory(session));

        var leased = await store.TryAcquireOrTakeoverLeaseAsync(
            DatasetId,
            Generation,
            AttemptNumber,
            "worker-a",
            TimeSpan.FromMinutes(2));

        Assert.NotNull(leased);
        Assert.Equal(ExpectedSourceRevision, leased.ExpectedSourceRevision);
        Assert.Equal(ExpectedRowVersion, leased.ExpectedRowVersion);
        Assert.Equal("worker-a", leased.OwnerId);
        Assert.Equal(1L, leased.FencingToken);
    }

    private static Dictionary<string, object?> BuildAttemptColumnValues() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["dataset_id"] = DatasetId,
        ["generation"] = Generation,
        ["attempt"] = AttemptNumber,
        ["state"] = "building",
        ["operation_id"] = OperationId,
        ["expected_source_revision"] = ExpectedSourceRevision,
        ["expected_row_version"] = ExpectedRowVersion,
        ["shadow_edge_table"] = "honua.net_roads_g3_a2_edges",
        ["shadow_vertex_table"] = "honua.net_roads_g3_a2_vertices",
        ["evidence_digest"] = null,
        ["failure_code"] = null,
        ["owner_id"] = null,
        ["fencing_token"] = 0L,
        ["lease_expires_at"] = Now.AddMinutes(2),
        ["last_heartbeat_at"] = null,
        ["created_at"] = Now,
        ["updated_at"] = Now,
        ["completed_at"] = null,
    };

    private sealed class SingleSessionFactory(IDatabaseSession session) : IDatabaseSessionFactory
    {
        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(session);

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => Task.FromResult(session);
    }

    // Populates returned row ordinals strictly from the SQL projection list (SELECT ... FROM / RETURNING ...),
    // so any mismatch between column order and MapAttempt ordinals fails immediately.
#pragma warning disable CA1852 // DispatchProxy subclasses this proxy type at runtime.
    private class AttemptSessionProxy : DispatchProxy
#pragma warning restore CA1852
    {
        private static readonly Dictionary<string, object?> GenerationColumns = new(StringComparer.OrdinalIgnoreCase)
        {
            ["dataset_id"] = DatasetId,
            ["generation"] = Generation,
            ["state"] = "dirty",
            ["edge_table"] = "honua.ways",
            ["vertex_table"] = "honua.ways_vertices_pgr",
            ["srid"] = 4326,
            ["source_revision"] = ExpectedSourceRevision,
            ["row_version"] = ExpectedRowVersion,
            ["failure_code"] = null,
            ["created_at"] = Now,
            ["updated_at"] = Now,
            ["activated_at"] = null,
            ["retired_at"] = null,
            ["base_generation"] = null,
        };

        private static readonly MethodInfo MapSingleMethod =
            typeof(AttemptSessionProxy).GetMethod(nameof(MapSingle), BindingFlags.NonPublic | BindingFlags.Instance)!;

        private static readonly MethodInfo MapStreamMethod =
            typeof(AttemptSessionProxy).GetMethod(nameof(MapStream), BindingFlags.NonPublic | BindingFlags.Instance)!;

        private Dictionary<string, object?> _attemptColumns = [];
        private IDatabaseSession _self = null!;
        private TimeSpan? _commandTimeout;

        public static IDatabaseSession Create(Dictionary<string, object?> attemptColumns)
        {
            var session = DispatchProxy.Create<IDatabaseSession, AttemptSessionProxy>();
            var proxy = (AttemptSessionProxy)(object)session;
            proxy._attemptColumns = attemptColumns;
            proxy._self = session;
            return session;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod!;
            return method.Name switch
            {
                "get_ConnectionString" => "scripted",
                "get_IsTransactional" => true,
                "get_CommandTimeout" => _commandTimeout,
                "set_CommandTimeout" => _commandTimeout = (TimeSpan?)args![0],
                nameof(IDatabaseSession.ExecuteAsync) => Task.FromResult(1),
                nameof(IDatabaseSession.BeginTransactionAsync) => Task.FromResult(_self),
                nameof(IDatabaseSession.CommitAsync) or nameof(IDatabaseSession.RollbackAsync) => Task.CompletedTask,
                nameof(IAsyncDisposable.DisposeAsync) => ValueTask.CompletedTask,
                nameof(IDatabaseSession.QuerySingleOrDefaultAsync) => HandleSingle(method, args!),
                nameof(IDatabaseSession.QueryAsync) => HandleStream(method, args!),
                _ => throw new NotSupportedException(method.Name),
            };
        }

        private static readonly MethodInfo ScalarResultMethod =
            typeof(AttemptSessionProxy).GetMethod(nameof(ScalarResult), BindingFlags.NonPublic | BindingFlags.Static)!;

        private object? HandleSingle(MethodInfo method, object?[] args)
        {
            var typeArg = method.GetGenericArguments()[0];
            var sql = (string)args[0]!;
            if (args.Length == 4)
            {
                return MapSingleMethod.MakeGenericMethod(typeArg).Invoke(this, [sql, args[1]]);
            }

            if (sql.Contains("COUNT(*)", StringComparison.OrdinalIgnoreCase))
            {
                return ScalarResultMethod.MakeGenericMethod(typeArg).Invoke(null, [0L]);
            }

            if (sql.Contains("COALESCE(MAX(attempt), 0) + 1", StringComparison.OrdinalIgnoreCase))
            {
                return ScalarResultMethod.MakeGenericMethod(typeArg).Invoke(null, [AttemptNumber]);
            }

            throw new NotSupportedException(sql);
        }

        private static Task<T?> ScalarResult<T>(long value) => Task.FromResult<T?>((T?)(object)value);

        private object? HandleStream(MethodInfo method, object?[] args)
        {
            var sql = (string)args[0]!;
            if (args.Length != 4)
            {
                throw new NotSupportedException(sql);
            }

            return MapStreamMethod.MakeGenericMethod(method.GetGenericArguments()[0]).Invoke(this, [sql, args[1], args[3]]);
        }

        private Task<T?> MapSingle<T>(string sql, Func<IDatabaseRow, T> rowMapper)
        {
            var source = sql.Contains("network_topology_generations", StringComparison.OrdinalIgnoreCase)
                ? GenerationColumns
                : _attemptColumns;
            return Task.FromResult<T?>(rowMapper(BuildRow(sql, source)));
        }

        private async IAsyncEnumerable<T> MapStream<T>(
            string sql,
            Func<IDatabaseRow, T> rowMapper,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return rowMapper(BuildRow(sql, _attemptColumns));
            await Task.CompletedTask;
        }

        private static NamedRow BuildRow(string sql, Dictionary<string, object?> columnValues)
        {
            var projection = ExtractProjectedColumns(sql);
            var values = new object?[projection.Length];
            for (var i = 0; i < projection.Length; i++)
            {
                if (!columnValues.TryGetValue(projection[i], out var value))
                {
                    throw new KeyNotFoundException($"Unknown projected column '{projection[i]}' in SQL: {sql}");
                }

                values[i] = value;
            }

            return new NamedRow(values);
        }

        private static string[] ExtractProjectedColumns(string sql)
        {
            var returningMatch = Regex.Match(sql, @"RETURNING\s+(?<cols>[^;]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            string raw;
            if (returningMatch.Success)
            {
                raw = returningMatch.Groups["cols"].Value;
            }
            else
            {
                var selectMatch = Regex.Match(sql, @"SELECT\s+(?<cols>.+?)\s+FROM\s+", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (!selectMatch.Success)
                {
                    throw new InvalidOperationException($"Could not parse projected columns from SQL: {sql}");
                }

                raw = selectMatch.Groups["cols"].Value;
            }

            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        private sealed class NamedRow(object?[] values) : IDatabaseRow
        {
            public int FieldCount => values.Length;

            public bool IsNull(int ordinal) => values[ordinal] is null;

            public T GetFieldValue<T>(int ordinal) => (T)values[ordinal]!;

            public int GetOrdinal(string name) => throw new NotSupportedException(name);
        }
    }
}

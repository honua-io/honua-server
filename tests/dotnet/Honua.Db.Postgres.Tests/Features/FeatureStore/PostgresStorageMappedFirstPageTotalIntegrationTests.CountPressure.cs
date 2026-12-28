// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    private IRuntimeTunableAdmissionGate? _admissionGate;
    private bool? _preferSerialSourceSpatialCounts;
    private PostgresBoundConnectionProvider? _boundProvider;
    private DataConnection? _boundConnection;

    [IntegrationTheory]
    [InlineData(MetadataV2GeometryType.Polygon)]
    [InlineData(MetadataV2GeometryType.LineString)]
    public async Task QueryAsync_QueuedOrderedViewport_PageAndCountConserveWorkersWhileSaturated(
        MetadataV2GeometryType geometryType)
    {
        await CreateCountProbeAsync(geometryType);
        _admissionGate = Substitute.For<IRuntimeTunableAdmissionGate>();
        var reader = CreateReader("probed_shapes", Reads.OnePass);
        var query = OrderedViewport(49, 2);
        var backend = await ReadBackendSettingsAsync();

        for (var pass = 0; pass < 8; pass++)
        {
            var waiting = pass % 2;
            _admissionGate.GetPressure().Returns(new DatabaseAdmissionPressure(6, 6, waiting, 0, 0));
            var page = await reader.QueryAsync(1, query);

            page.TotalCount.Should().Be(150);
            page.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(1, 100).Select(id => (long)id));
            page.Items[0].Attributes["name"].Should().Be(waiting == 1 ? "force_custom_plan 0 off" : "force_custom_plan 2 on");
            (await ReadCountProbeAsync()).Should().Be(waiting == 1 ? "force_custom_plan 0 off" : "force_custom_plan 2 on");
            await AssertSessionRestoredAsync();
            (await ReadBackendSettingsAsync()).Should().Be(backend);
        }

        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains("/* honua:custom-ordered-viewport */ COUNT(*)", StringComparison.Ordinal));
        statements.Should().Contain(sql => sql.Contains("/* honua:serial-ordered-viewport-count */", StringComparison.Ordinal) &&
                                           sql.Contains("COUNT(*)", StringComparison.Ordinal));
        statements.Should().Contain(sql => sql.Contains("/* honua:serial-ordered-viewport-page */", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryPageAsync_QueuedViewport_RespectsReadPolicyIndependentlyOfCountPolicy()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        _preferSerialSourceSpatialCounts = false;
        SetAdmissionPressure(1);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 2);
        var probe = query with { Where = "1=1" };

        var page = await reader.QueryPageAsync(1, probe);
        page.Items[0].Attributes["name"].Should().Be("force_custom_plan 0 off");
        page.HasMoreResults.Should().BeTrue();
        await AssertSessionRestoredAsync();

        var optedOut = CreateReader("shapes", Reads.PageThenCount);
        var ordinary = await optedOut.QueryPageAsync(1, probe);
        ordinary.Items[0].Attributes["name"].Should().Be("force_custom_plan 2 on");
        ordinary.Items.Select(row => row.Id).Should().Equal(page.Items.Select(row => row.Id));
        await using (var stream = reader.StreamFeaturesAsync(1, query).GetAsyncEnumerator())
        {
            (await stream.MoveNextAsync()).Should().BeTrue();
            stream.Current.Attributes["name"].Should().Be("force_custom_plan 0 off");
        }
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task CountAsync_QueuedOrderedViewport_SourceBindingUsesSharedGate()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.serial_shapes AS SELECT * FROM {_schema}.shapes
            WHERE current_setting('max_parallel_workers_per_gather') = '0' AND current_setting('jit') = 'off';
            """);
        using var gate = CreateCountGate();
        using var primary = CreateGatedProvider(gate);
        using var cache = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        _boundProvider = new PostgresBoundConnectionProvider(cache, primary);
        _boundConnection = new DataConnection
        {
            Id = _schema,
            IsEncrypted = false,
            ConnectionString = PlannerBaselineConnectionString()
        };
        var reader = CreateReader("serial_shapes", Reads.OnePass);
        var query = OrderedViewport(49, 2);

        (await reader.CountAsync(1, query)).Should().Be(0);
        var (count, next) = await StartQueuedCountAsync(gate, () => reader.CountAsync(1, query));
        (await count).Should().Be(150);
        await AssertCountSlotReleasedAsync(gate, next);
        (await reader.CountAsync(1, query)).Should().Be(0);
        gate.GetPressure().InFlight.Should().Be(0);
    }

    [IntegrationTest]
    public async Task CountAsync_BoundSourceCancelActiveQueuedCount_ReleasesSlotAndRestoresBoundBackend()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        using var gate = CreateCountGate();
        using var primary = CreateGatedProvider(gate);
        using var cache = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        var baseline = await ConfigureSinglePoolBoundSourceAsync(cache, primary);
        var query = OrderedViewport(49, 2) with { Limit = 201 };

        await using var blocker = await fixture.DataSource.OpenConnectionAsync();
        await CreateBlockingViewAsync(blocker);
        await using var transaction = await blocker.BeginTransactionAsync();
        await LockCountBackendAsync(blocker, transaction);

        using var cancellation = new CancellationTokenSource();
        var reader = CreateReader("blocking_shapes", Reads.OnePass);
        var (count, next) = await StartQueuedCountAsync(gate, () => reader.CountAsync(1, query, cancellation.Token));
        try
        {
            await WaitForBlockedCountAsync(transaction, baseline.Pid, count);
        }
        finally
        {
            await CancelAndAssertCountAsync(cancellation, count);
        }

        await AssertCountSlotReleasedAsync(gate, next);
        await transaction.RollbackAsync();
        (await ReadBoundBackendSettingsAsync()).Should().Be(baseline);
        (await reader.CountAsync(1, query)).Should().Be(150);
        gate.GetPressure().InFlight.Should().Be(0);
    }

    [IntegrationTest]
    public async Task CountAsync_BoundSourceFailedQueuedCount_ReleasesSlotAndRestoresBoundBackend()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.failing_shapes AS SELECT * FROM {_schema}.shapes
            WHERE CASE WHEN name = 'force_custom_plan 0 off' THEN 1 / 0 > 0 ELSE true END;
            """);
        using var gate = CreateCountGate();
        using var primary = CreateGatedProvider(gate);
        using var cache = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        var baseline = await ConfigureSinglePoolBoundSourceAsync(cache, primary);
        var query = OrderedViewport(49, 2) with { Limit = 201 };

        var failingReader = CreateReader("failing_shapes", Reads.OnePass);
        var (failedCount, failedNext) = await StartQueuedCountAsync(gate, () => failingReader.CountAsync(1, query));
        Func<Task> failedAct = () => failedCount;
        await failedAct.Should().ThrowAsync<PostgresException>();

        await AssertCountSlotReleasedAsync(gate, failedNext);
        (await ReadBoundBackendSettingsAsync()).Should().Be(baseline);
        (await CreateReader("shapes", Reads.OnePass).CountAsync(1, query)).Should().Be(150);
        gate.GetPressure().InFlight.Should().Be(0);
    }

    private async Task<(int Pid, string Settings)> ConfigureSinglePoolBoundSourceAsync(
        SecureConnectionDataSourceCache cache, CachingDatabaseConnectionProvider primary)
    {
        var boundSettings = new NpgsqlConnectionStringBuilder(PlannerBaselineConnectionString())
        {
            MaxPoolSize = 1,
            MinPoolSize = 0,
            NoResetOnClose = true,
            ApplicationName = _schema + "_bound"
        };
        _boundProvider = new PostgresBoundConnectionProvider(cache, primary);
        _boundConnection = new DataConnection
        {
            Id = _schema + "_bound",
            IsEncrypted = false,
            ConnectionString = boundSettings.ConnectionString
        };
        var baseline = await ReadBoundBackendSettingsAsync();
        baseline.Settings.Should().Be("auto 2 on");
        return baseline;
    }

    private async Task<(int Pid, string Settings)> ReadBoundBackendSettingsAsync()
    {
        await using var lease = await _boundProvider!.OpenConnectionAsync(
            _boundConnection!.Id, _boundConnection.ConnectionString);
        await using var command = new NpgsqlCommand($"SELECT {PlannerSettingsSql}", lease.Connection);
        return (lease.Connection.ProcessID, (string)(await command.ExecuteScalarAsync())!);
    }

    public enum CountPath { Standalone, BeforeStream }

    [IntegrationTheory]
    [InlineData(CountPath.Standalone)]
    [InlineData(CountPath.BeforeStream)]
    public async Task CountAsync_CancelActiveQueuedCount_ReleasesSlotAndRestoresSameBackend(CountPath path)
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        using var gate = CreateCountGate();
        using var primary = CreateGatedProvider(gate);
        _provider = primary;
        var reader = CreateReader("blocking_shapes", Reads.OnePass);
        var query = OrderedViewport(49, 2) with { Limit = 201 };
        var backend = await ReadBackendSettingsAsync();
        backend.Settings.Should().Be("auto 2 on");
        await using var blocker = await fixture.DataSource.OpenConnectionAsync();
        await CreateBlockingViewAsync(blocker);
        await using var transaction = await blocker.BeginTransactionAsync();
        await LockCountBackendAsync(blocker, transaction);

        using var cancellation = new CancellationTokenSource();
        async Task<long> CountForStreamAsync()
        {
            await using var page = await reader.TryOpenCountedPageAsync(1, query, cancellation.Token);
            return page!.TotalCount;
        }

        var (count, next) = await StartQueuedCountAsync(gate, path == CountPath.Standalone
            ? () => reader.CountAsync(1, query, cancellation.Token)
            : CountForStreamAsync);
        try
        {
            await WaitForBlockedCountAsync(transaction, backend.Pid, count);
        }
        finally
        {
            await CancelAndAssertCountAsync(cancellation, count);
        }

        await AssertCountSlotReleasedAsync(gate, next);
        await transaction.RollbackAsync();
        (await ReadBackendSettingsAsync()).Should().Be(backend);
        (await reader.CountAsync(1, query)).Should().Be(150);
        gate.GetPressure().InFlight.Should().Be(0);
    }

    private static async Task LockCountBackendAsync(NpgsqlConnection blocker, NpgsqlTransaction transaction)
    {
        await using var acquire = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(pg_backend_pid(), pg_backend_pid())", blocker, transaction);
        await acquire.ExecuteNonQueryAsync();
    }

    private static async Task CancelAndAssertCountAsync(CancellationTokenSource cancellation, Task<long> count)
    {
        await cancellation.CancelAsync();
        Func<Task> result = () => count;
        await result.Should().ThrowAsync<OperationCanceledException>();
    }

    [IntegrationTest]
    public async Task CountAsync_QueuedOrderedViewport_PreservesExplicitGenericPlanAndRestoresSettings()
    {
        await CreateCountProbeAsync(MetadataV2GeometryType.LineString);
        await ForceGenericPlanAsync();
        SetAdmissionPressure(1);
        var reader = CreateReader("probed_shapes", Reads.OnePass);
        var backend = await ReadBackendSettingsAsync();

        (await reader.CountAsync(1, OrderedViewport(49, 2) with { Limit = 1000 })).Should().Be(150);
        (await ReadCountProbeAsync()).Should().Be("force_generic_plan 0 off");
        await AssertSessionRestoredAsync();
        (await ReadBackendSettingsAsync()).Should().Be(backend);
    }

    [IntegrationTheory]
    [InlineData(5, 6)]
    [InlineData(1, 1)]
    public async Task CountAsync_QueuedOrderedViewport_RespectsHeadroomAndSingleReader(int inFlight, int limit)
    {
        SetAdmissionPressure(1, inFlight, limit);
        await AssertOrdinaryCountAsync();
    }

    [IntegrationTest]
    public async Task CountAsync_QueuedOrderedViewport_RespectsOptOut()
    {
        _preferSerialSourceSpatialCounts = false;
        SetAdmissionPressure(1);
        await AssertOrdinaryCountAsync();
    }

    private async Task AssertOrdinaryCountAsync()
    {
        await CreateCountProbeAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("probed_shapes", Reads.OnePass);

        (await reader.CountAsync(1, OrderedViewport(49, 2))).Should().Be(150);
        (await ReadCountProbeAsync()).Should().Be("force_custom_plan 2 on");
    }

    private void SetAdmissionPressure(int queuedWaiters, int inFlight = 6, int limit = 6)
    {
        _admissionGate = Substitute.For<IRuntimeTunableAdmissionGate>();
        _admissionGate.GetPressure().Returns(new DatabaseAdmissionPressure(inFlight, limit, queuedWaiters, 0, 0));
    }

    private static QueryConcurrencyGate CreateCountGate() => new(new ConnectionLimits
    {
        MaxConcurrentQueries = 2,
        AdaptiveConcurrencyEnabled = false,
        ConnectionAcquisitionTimeoutSeconds = 30
    });

    private CachingDatabaseConnectionProvider CreateGatedProvider(QueryConcurrencyGate gate)
    {
        _admissionGate = gate;
        return new CachingDatabaseConnectionProvider(_source,
            NullLogger<CachingDatabaseConnectionProvider>.Instance, concurrencyGate: gate);
    }

    private static async Task<(Task<long> Count, Task<bool> Next)> StartQueuedCountAsync(
        QueryConcurrencyGate gate, Func<Task<long>> startCount)
    {
        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();
        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();
        var count = startCount();
        gate.GetPressure().QueuedWaiters.Should().Be(1);
        var next = gate.WaitAsync(CancellationToken.None);
        gate.GetPressure().QueuedWaiters.Should().Be(2);

        // The count acquires the first released slot with another request still waiting.
        gate.Release();
        return (count, next);
    }

    private static async Task AssertCountSlotReleasedAsync(QueryConcurrencyGate gate, Task<bool> next)
    {
        (await next.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        gate.GetPressure().InFlight.Should().Be(2);
        gate.Release(2);
        gate.GetPressure().InFlight.Should().Be(0);
    }

    private async Task CreateBlockingViewAsync(NpgsqlConnection blocker)
    {
        // Block only after the count has applied all three transaction-local planner settings.
        await using var create = new NpgsqlCommand($"""
            CREATE VIEW {_schema}.blocking_shapes AS SELECT * FROM {_schema}.shapes
            WHERE CASE WHEN name = 'force_custom_plan 0 off'
                THEN pg_advisory_xact_lock({blocker.ProcessID}, {blocker.ProcessID}) IS NOT NULL
                ELSE true END;
            """, blocker);
        await create.ExecuteNonQueryAsync();
    }

    private static async Task WaitForBlockedCountAsync(NpgsqlTransaction transaction, int backendPid, Task count)
    {
        await using var observe = new NpgsqlCommand(
            "SELECT pg_backend_pid() = ANY(pg_blocking_pids($1))", transaction.Connection, transaction);
        observe.Parameters.AddWithValue(backendPid);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!(bool)(await observe.ExecuteScalarAsync(timeout.Token))!)
        {
            count.IsCompleted.Should().BeFalse("the serial count must reach the advisory lock before cancellation");
            await Task.Delay(20, timeout.Token);
        }
    }

    private async Task CreateCountProbeAsync(MetadataV2GeometryType geometryType)
    {
        await CreateShapesAsync(geometryType);
        // The count projects no attributes. A volatile predicate records its settings on the single pooled backend.
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.probed_shapes AS SELECT * FROM {_schema}.shapes
            WHERE set_config('probe.viewport_plan', name, false) IS NOT NULL;
            """);
    }

    private async Task<string> ReadCountProbeAsync()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT current_setting('probe.viewport_plan')", connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}

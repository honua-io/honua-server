// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed partial class LayerSourceDriftProbeTests
{
    private const string ServiceId = "service.parcels";

    private static readonly MetadataV2Status Active = new() { Lifecycle = MetadataV2LifecycleStatus.Active };

    private readonly ITableDiscoveryService _discovery = Substitute.For<ITableDiscoveryService>();
    private readonly ISecureConnectionResolver _connections = Substitute.For<ISecureConnectionResolver>();
    private readonly ManualTimerClock _clock = new();
    private readonly HashSet<int> _layersWithoutTable = [];

    public LayerSourceDriftProbeTests()
    {
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(call => _layersWithoutTable.Contains(LayerIdOf(call.Arg<TableDiscoveryLookup>())) ? null : SourceTable());
        _discovery.DiscoverPostGisTablesAsync(Arg.Any<DbConnection>(), Arg.Any<CancellationToken>()).Returns([]);
    }

    [UnitTest]
    public async Task ScanAsync_MoreLayersThanOnePass_ChecksTheRemainingLayersOnTheNextPass()
    {
        const int LastLayerId = LayerValidationSourceDriftProbe.MaxLayersPerPass + 1;
        _layersWithoutTable.Add(LastLayerId);
        var probe = CreateProbe(Enumerable.Range(1, LastLayerId).Select(id => new LayerSource(id)));

        var firstPass = await probe.ScanAsync(CancellationToken.None);
        var secondPass = await probe.ScanAsync(CancellationToken.None);

        Assert.True(firstPass.Truncated);
        Assert.Equal([LastLayerId], firstPass.UncheckedLayerIds);
        Assert.False(secondPass.Truncated);
        Assert.Empty(secondPass.UncheckedLayerIds);
        Assert.Equal(LastLayerId, Assert.Single(secondPass.DriftedLayers).StorageLayerId);
    }

    [UnitTest]
    public async Task ScanAsync_UnreachableExternalDatabase_WaitsForItOnceAndChecksTheOtherLayers()
    {
        var unreachable = Guid.NewGuid();
        _connections.ResolveConnectionStringAsync(unreachable, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var neverConnects = Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
            _clock.ElapseTimersUpTo(LayerValidationSourceDriftProbe.LayerTimeLimit);
            await neverConnects;
            return string.Empty;
        });
        _layersWithoutTable.Add(3);
        var probe = CreateProbe([new(1, unreachable), new(2, unreachable), new(3)]);

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal([1, 2], scan.UncheckedLayerIds);
        Assert.Equal(3, Assert.Single(scan.DriftedLayers).StorageLayerId);
        await _connections.Received(1).ResolveConnectionStringAsync(unreachable, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ScanAsync_UnreachableExternalDatabase_IsTriedAgainAfterTheRetryDelay()
    {
        var unresolvable = Guid.NewGuid();
        _connections.ResolveConnectionStringAsync(unresolvable, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<string>(new UnauthorizedAccessException()));
        var probe = CreateProbe([new(1, unresolvable)]);

        await probe.ScanAsync(CancellationToken.None);
        await probe.ScanAsync(CancellationToken.None);
        await _connections.Received(1).ResolveConnectionStringAsync(unresolvable, Arg.Any<CancellationToken>());
        _clock.Now += LayerSourceDriftSweep.UnreachableConnectionRetry;
        await probe.ScanAsync(CancellationToken.None);

        await _connections.Received(2).ResolveConnectionStringAsync(unresolvable, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void LeastRecentlyInspectedFirst_LayerThatMadeItsConnectionWait_ComesAfterTheLayersItHeldUp()
    {
        var sweep = new LayerSourceDriftSweep(_clock);

        sweep.RecordInspection(1, LayerSourceDriftCheck.Inconclusive);
        sweep.RecordSkipped(2);

        Assert.Equal([2, 1], sweep.LeastRecentlyInspectedFirst([1, 2]));
    }

    [IntegrationTest]
    public async Task ScanAsync_QueryFailsForOneExternalLayer_ChecksTheOtherLayersOnItsConnection()
    {
        var database = new DatabaseFixtureAdapter();
        await database.InitializeAsync();
        try
        {
            var connection = Guid.NewGuid();
            _connections.ResolveConnectionStringAsync(connection, Arg.Any<CancellationToken>()).Returns(database.ConnectionString);
            _discovery.DiscoverTableAsync(
                    Arg.Any<DbConnection>(), Arg.Is<TableDiscoveryLookup>(lookup => lookup.Table == "layer_1"), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromException<TableInfo?>(new TimeoutException()));
            _layersWithoutTable.Add(2);
            var probe = CreateProbe([new(1, connection), new(2, connection)]);

            var scan = await probe.ScanAsync(CancellationToken.None);

            Assert.Equal([1], scan.UncheckedLayerIds);
            Assert.Equal(2, Assert.Single(scan.DriftedLayers).StorageLayerId);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    [UnitTest]
    public async Task ScanAsync_PassTimeLimitReached_ResumesAtTheInterruptedLayer()
    {
        var interrupted = true;
        async Task<TableInfo?> DiscoverSecondLayerAsync(CancellationToken cancellationToken)
        {
            if (interrupted)
            {
                var neverFinishes = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                _clock.ElapseTimersUpTo(LayerValidationSourceDriftProbe.PassTimeLimit);
                await neverFinishes;
            }

            return SourceTable();
        }

        _discovery.DiscoverTableAsync(
                Arg.Any<DbConnection>(), Arg.Is<TableDiscoveryLookup>(lookup => lookup.Table == "layer_2"), Arg.Any<CancellationToken>())
            .Returns(call => DiscoverSecondLayerAsync(call.Arg<CancellationToken>()));
        var probe = CreateProbe([new(1), new(2), new(3)]);

        var firstPass = await probe.ScanAsync(CancellationToken.None);
        interrupted = false;
        var secondPass = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal([2, 3], firstPass.UncheckedLayerIds);
        Assert.Empty(secondPass.UncheckedLayerIds);
    }

    [UnitTest]
    public async Task ScanAsync_DriftedLayerThatCannotBeCheckedAgain_KeepsItsLastResult()
    {
        _layersWithoutTable.Add(1);
        var probe = CreateProbe([new(1)]);
        await probe.ScanAsync(CancellationToken.None);
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<TableInfo?>(new TimeoutException()));

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal(1, Assert.Single(scan.DriftedLayers).StorageLayerId);
        Assert.Equal([1], scan.UncheckedLayerIds);
        Assert.Equal(1, scan.FailedLayerChecks);
    }

    [UnitTest]
    public async Task ScanAsync_ColumnsOfTheSourceTableCannotBeRead_LeavesTheLayerUnchecked()
    {
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(new TableInfo { Schema = "public", Table = "source", Columns = [] });
        var probe = CreateProbe([new(1)]);

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Empty(scan.DriftedLayers);
        Assert.Equal([1], scan.UncheckedLayerIds);
    }

    [UnitTest]
    public async Task ScanAsync_LayerIdThatMatchesTwoResources_LeavesTheLayerUnchecked()
    {
        var graph = BuildGraph([new(1), new(2)]);
        var ambiguous = graph with
        {
            StorageBindings = graph.StorageBindings.Select(binding => binding with { StorageLayerId = 1 }).ToArray(),
        };
        var probe = CreateProbe(new TestMetadataV2GraphProvider(ambiguous));

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal([1], scan.UncheckedLayerIds);
    }

    [UnitTest]
    public async Task ScanAsync_LayerDisabledInEveryService_IsForgotten()
    {
        _layersWithoutTable.UnionWith([1, 2]);
        var graph = BuildGraph([new(1), new(2)]);
        var sweep = new LayerSourceDriftSweep(_clock);
        await CreateProbe(new TestMetadataV2GraphProvider(graph), new ProbeOverrides { Sweep = sweep }).ScanAsync(CancellationToken.None);
        var disabled = Active with { Lifecycle = MetadataV2LifecycleStatus.Retired };
        var withoutSecondLayer = graph with
        {
            Publications = [graph.Publications[0], graph.Publications[1] with { Status = disabled }],
        };

        var scan = await CreateProbe(new TestMetadataV2GraphProvider(withoutSecondLayer), new ProbeOverrides { Sweep = sweep }).ScanAsync(CancellationToken.None);

        Assert.Equal(1, Assert.Single(scan.DriftedLayers).StorageLayerId);
        Assert.Empty(scan.UncheckedLayerIds);
    }

    [UnitTest]
    public async Task ScanAsync_CachedLayerResult_PreservesOriginalObservedAt()
    {
        var firstTime = _clock.Now;
        var probe = CreateProbe([new(1)]);
        var first = await probe.ScanAsync(CancellationToken.None);
        Assert.Equal(firstTime, first.OldestObservedAt);

        _clock.Now = firstTime.AddMinutes(10);
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<TableInfo?>(new TimeoutException()));

        var second = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal(firstTime, second.OldestObservedAt);
    }

    [UnitTest]
    public async Task ScanAsync_ColumnRenamedOnlyByCase_ReportsDriftedColumn()
    {
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(new TableInfo
            {
                Schema = "public",
                Table = "layer_1",
                Columns =
                [
                    new() { Name = "id", DataType = "integer", IsPrimaryKey = true },
                    new() { Name = "Owner_Name", DataType = "text" },
                ],
            });
        var layer = new LayerSource(1) { ExtraFields = [new() { Name = "owner_name", Type = MetadataV2FieldType.String }] };

        var scan = await CreateProbe([layer]).ScanAsync(CancellationToken.None);

        var drifted = Assert.Single(scan.DriftedLayers);
        Assert.Equal(1, drifted.StorageLayerId);
        Assert.False(drifted.SourceMissing);
        Assert.Equal(["owner_name"], drifted.ChangedColumns);
    }

    [UnitTest]
    public async Task ScanAsync_ColumnTypeFamilyChanged_ReportsDriftedColumn()
    {
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(new TableInfo
            {
                Schema = "public",
                Table = "layer_1",
                Columns =
                [
                    new() { Name = "id", DataType = "integer", IsPrimaryKey = true },
                    new() { Name = "population", DataType = "text" },
                ],
            });
        var layer = new LayerSource(1) { ExtraFields = [new() { Name = "population", Type = MetadataV2FieldType.Integer }] };

        var scan = await CreateProbe([layer]).ScanAsync(CancellationToken.None);

        var drifted = Assert.Single(scan.DriftedLayers);
        Assert.Equal(1, drifted.StorageLayerId);
        Assert.False(drifted.SourceMissing);
        Assert.Equal(["population"], drifted.ChangedColumns);
    }

    [UnitTest]
    public async Task ScanAsync_BrokenSqlQueryLayerBinding_ReportsDriftedLayer()
    {
        var layer = new LayerSource(1)
        {
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding { Sql = "DELETE FROM parcels" },
        };

        var scan = await CreateProbe([layer]).ScanAsync(CancellationToken.None);

        var drifted = Assert.Single(scan.DriftedLayers);
        Assert.Equal(1, drifted.StorageLayerId);
    }

    [UnitTest]
    public async Task ScanAsync_RecordedSourceChangeInLog_ReportsDriftedLayer()
    {
        var changeLog = new InMemoryLayerSourceChangeLog();
        await changeLog.RecordAsync(
            new LayerSourceChange(1, ["owner_name"]) { DetectedAt = _clock.Now },
            CancellationToken.None);
        var graph = new TestMetadataV2GraphProvider(BuildGraph([new(1)]));
        using var provider = BuildDriftServiceProvider(graph, changeLog);
        using var scope = provider.CreateScope();
        var probe = scope.ServiceProvider.GetRequiredService<OpsFindingsExtendedSignals>().LayerSourceDriftProbe!;
        Assert.NotNull(Assert.IsType<LayerValidationSourceDriftProbe>(probe).Logger);

        var scan = await probe.ScanAsync(CancellationToken.None);

        var drifted = Assert.Single(scan.DriftedLayers);
        Assert.Equal(1, drifted.StorageLayerId);
        Assert.Equal(["owner_name"], drifted.ChangedColumns);
    }

    private ServiceProvider BuildDriftServiceProvider(
        TestMetadataV2GraphProvider graph,
        ILayerSourceChangeLog changeLog)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(Substitute.For<IComposeExecutorClient>());
        services.AddSingleton<IOptionsMonitor<ControlPlaneOptions>>(new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()));
        services.AddSingleton(Options.Create(new ComposeExecutorOptions()));
        services.AddSingleton<IMetadataV2GraphProvider>(graph);
        services.AddSingleton(_discovery);
        services.AddSingleton(Substitute.For<IAdoNetDatabaseConnectionProvider>());
        services.AddSingleton(_connections);
        services.AddSingleton(Substitute.For<IFilterExpressionService>());
        services.AddScoped<LayerValidationDependencies>();
        services.AddScoped<LayerValidationService>();
        services.AddSingleton(changeLog);
        services.AddObservability(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }

    private sealed record ProbeOverrides
    {
        public LayerSourceDriftSweep? Sweep { get; init; }

        public Func<DbConnection, SqlQueryIntrospectionRequest, CancellationToken, Task<SqlQueryIntrospectionResult>>? SqlQueryIntrospector { get; init; }

        public ILayerSourceChangeLog? ChangeLog { get; init; }

        public ILogger<LayerValidationSourceDriftProbe>? Logger { get; init; }

        public ILogger<LayerValidationService>? ValidationLogger { get; init; }
    }

    [UnitTest]
    public async Task ScanAsync_WhenValidationThrowsUnexpectedException_LogsWarningWithLayerIdAndException()
    {
        var logger = new MockLogger<LayerValidationSourceDriftProbe>();
        var thrown = new InvalidOperationException("unexpected discovery failure");
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<TableInfo?>(thrown));
        var probe = CreateProbe([new(42)], new ProbeOverrides { Logger = logger });

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal([42], scan.UncheckedLayerIds);
        Assert.Equal(1, scan.FailedLayerChecks);
        var entry = Assert.Single(logger.LogCalls, call => call.LogLevel == LogLevel.Warning);
        Assert.Same(thrown, entry.Exception);
        Assert.Contains("42", entry.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task ScanAsync_WhenPassTimeLimitCancelsLayerCheck_LogsDebugInsteadOfWarning()
    {
        var logger = new MockLogger<LayerValidationSourceDriftProbe>();
        async Task<TableInfo?> WaitUntilPassLimitAsync(CancellationToken cancellationToken)
        {
            var neverFinishes = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            _clock.ElapseTimersOf(LayerValidationSourceDriftProbe.PassTimeLimit);
            await neverFinishes;
            return SourceTable();
        }

        _discovery.DiscoverTableAsync(
                Arg.Any<DbConnection>(), Arg.Is<TableDiscoveryLookup>(lookup => lookup.Table == "layer_2"), Arg.Any<CancellationToken>())
            .Returns(call => WaitUntilPassLimitAsync(call.Arg<CancellationToken>()));
        var probe = CreateProbe([new(1), new(2)], new ProbeOverrides { Logger = logger });

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal([2], scan.UncheckedLayerIds);
        Assert.DoesNotContain(logger.LogCalls, call => call.LogLevel == LogLevel.Warning);
        var debug = Assert.Single(logger.LogCalls, call => call.LogLevel == LogLevel.Debug);
        Assert.IsAssignableFrom<OperationCanceledException>(debug.Exception);
        Assert.Contains("2", debug.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task ScanAsync_WhenLayerTimeLimitCancelsLayerCheck_LogsWarningWithLayerId()
    {
        var logger = new MockLogger<LayerValidationSourceDriftProbe>();
        var unreachable = Guid.NewGuid();
        _connections.ResolveConnectionStringAsync(unreachable, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var neverConnects = Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
            _clock.ElapseTimersUpTo(LayerValidationSourceDriftProbe.LayerTimeLimit);
            await neverConnects;
            return string.Empty;
        });
        var probe = CreateProbe([new(7, unreachable)], new ProbeOverrides { Logger = logger });

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal([7], scan.UncheckedLayerIds);
        var entry = Assert.Single(logger.LogCalls, call => call.LogLevel == LogLevel.Warning);
        Assert.IsAssignableFrom<OperationCanceledException>(entry.Exception);
        Assert.Contains("7", entry.Message, StringComparison.Ordinal);
    }

    private LayerValidationSourceDriftProbe CreateProbe(
        IEnumerable<LayerSource> layers,
        ProbeOverrides? overrides = null)
        => CreateProbe(new TestMetadataV2GraphProvider(BuildGraph(layers.ToArray())), overrides);

    private LayerValidationSourceDriftProbe CreateProbe(
        TestMetadataV2GraphProvider graph,
        ProbeOverrides? overrides = null)
    {
        var validation = new LayerValidationService(
            new LayerValidationDependencies(_discovery, Substitute.For<IAdoNetDatabaseConnectionProvider>(), _connections)
            {
                SqlQueryIntrospector = overrides?.SqlQueryIntrospector,
                Logger = overrides?.ValidationLogger,
            },
            Substitute.For<IFilterExpressionService>(),
            graph);
        return new LayerValidationSourceDriftProbe(graph, validation, overrides?.Sweep ?? new LayerSourceDriftSweep(_clock))
        {
            SourceChangeLog = overrides?.ChangeLog,
            Logger = overrides?.Logger,
        };
    }

    private static MetadataV2Graph BuildGraph(LayerSource[] layers) => new()
    {
        Resources = layers.Select(Resource).ToArray(),
        StorageBindings = layers.Select(StorageBinding).ToArray(),
        Services = [new() { Metadata = new() { Id = ServiceId, Name = "Parcels" }, Status = Active, Route = "/parcels" }],
        Publications = layers.Select(Publication).ToArray(),
    };

    private static MetadataV2Object Resource(LayerSource layer) => new()
    {
        Metadata = new() { Id = ResourceId(layer), Name = TableName(layer.LayerId) },
        Type = MetadataV2ObjectType.Table,
        Status = Active,
        StorageBindingIds = [BindingId(layer)],
        SchemaFields = [new() { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] }, .. layer.ExtraFields ?? []],
    };

    private static MetadataV2StorageBinding StorageBinding(LayerSource layer)
    {
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("id"),
            ["storageSrid"] = JsonSerializer.SerializeToElement(4326),
            ["sourceBacked"] = JsonSerializer.SerializeToElement("true"),
        };
        if (!string.IsNullOrWhiteSpace(layer.AttributesColumn))
        {
            options["attributesColumn"] = JsonSerializer.SerializeToElement(layer.AttributesColumn);
        }

        return new MetadataV2StorageBinding
        {
            Metadata = new() { Id = BindingId(layer), Name = BindingId(layer) },
            ResourceId = ResourceId(layer),
            ConnectionId = layer.ConnectionId?.ToString("D"),
            Status = Active,
            StorageType = layer.StorageType,
            Locator = $"public.{TableName(layer.LayerId)}",
            StorageLayerId = layer.LayerId,
            SqlQuery = layer.SqlQuery,
            Options = options,
        };
    }

    private static MetadataV2Layer Publication(LayerSource layer) => new()
    {
        Metadata = new() { Id = $"publication.{layer.LayerId}", Name = TableName(layer.LayerId) },
        ServiceId = ServiceId,
        ResourceId = ResourceId(layer),
        StorageBindingId = BindingId(layer),
        Status = Active,
        Identifier = new() { Value = layer.LayerId.ToString(CultureInfo.InvariantCulture), IsNumeric = true },
        PublicationType = MetadataV2LayerType.OgcCollection,
        IsPrimary = true,
    };

    private static TableInfo SourceTable() => new()
    {
        Schema = "public",
        Table = "source",
        Columns = [new() { Name = "id", DataType = "integer", IsPrimaryKey = true }],
    };

    private static string ResourceId(LayerSource layer) => $"resource.{layer.LayerId}";

    private static string BindingId(LayerSource layer) => $"storage.{layer.LayerId}";

    private static string TableName(int layerId) => $"layer_{layerId}";

    private static int LayerIdOf(TableDiscoveryLookup lookup)
        => int.Parse(lookup.Table.AsSpan("layer_".Length), CultureInfo.InvariantCulture);

    private sealed record LayerSource(int LayerId, Guid? ConnectionId = null)
    {
        public IReadOnlyList<MetadataV2Field>? ExtraFields { get; init; }

        public MetadataV2StorageType StorageType { get; init; } = MetadataV2StorageType.RelationalTable;

        public MetadataV2SqlQueryBinding? SqlQuery { get; init; }

        public string? AttributesColumn { get; init; }
    }

    internal sealed class InMemoryLayerSourceChangeLog : ILayerSourceChangeLog
    {
        private readonly ConcurrentDictionary<int, LayerSourceChange> _changes = new();

        public Task RecordAsync(LayerSourceChange change, CancellationToken cancellationToken)
        {
            _changes.TryAdd(change.StorageLayerId, change);
            return Task.CompletedTask;
        }

        public Task<LayerSourceChange?> FindAsync(int storageLayerId, CancellationToken cancellationToken)
            => Task.FromResult(_changes.GetValueOrDefault(storageLayerId));

        public Task<IReadOnlyList<LayerSourceChange>> ListAsync(
            IReadOnlyCollection<int> storageLayerIds,
            CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<LayerSourceChange>>(
                storageLayerIds.Select(id => _changes.GetValueOrDefault(id)).OfType<LayerSourceChange>().ToArray());

        public Task ClearAsync(int storageLayerId, CancellationToken cancellationToken)
        {
            _changes.TryRemove(storageLayerId, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimerClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];

        public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(() => callback(state), dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void ElapseTimersUpTo(TimeSpan dueTime) => Elapse(timer => timer.DueTime <= dueTime);

        public void ElapseTimersOf(TimeSpan dueTime) => Elapse(timer => timer.DueTime == dueTime);

        private void Elapse(Func<ManualTimer, bool> isDue)
        {
            foreach (var timer in _timers.Where(isDue).ToArray())
            {
                timer.Fire();
            }
        }

        private sealed class ManualTimer(Action callback, TimeSpan dueTime) : ITimer
        {
            private bool _disposed;

            public TimeSpan DueTime { get; } = dueTime;

            public void Fire()
            {
                if (!_disposed)
                {
                    callback();
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}

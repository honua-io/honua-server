// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class LayerSourceDriftProbeTests
{
    private const string ServiceId = "service.parcels";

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

    private LayerValidationSourceDriftProbe CreateProbe(IEnumerable<LayerSource> layers)
    {
        var graph = new TestMetadataV2GraphProvider(BuildGraph(layers.ToArray()));
        var validation = new LayerValidationService(
            new LayerValidationDependencies(_discovery, Substitute.For<IAdoNetDatabaseConnectionProvider>(), _connections),
            Substitute.For<IFilterExpressionService>(),
            graph);
        return new LayerValidationSourceDriftProbe(graph, validation, new LayerSourceDriftSweep(_clock));
    }

    private static MetadataV2Graph BuildGraph(LayerSource[] layers)
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        return new MetadataV2Graph
        {
            Resources = layers.Select(layer => new MetadataV2Object
            {
                Metadata = new() { Id = ResourceId(layer), Name = TableName(layer.LayerId) },
                Type = MetadataV2ObjectType.Table,
                Status = active,
                StorageBindingIds = [BindingId(layer)],
                SchemaFields = [new() { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] }],
            }).ToArray(),
            StorageBindings = layers.Select(layer => new MetadataV2StorageBinding
            {
                Metadata = new() { Id = BindingId(layer), Name = BindingId(layer) },
                ResourceId = ResourceId(layer),
                ConnectionId = layer.ConnectionId?.ToString("D"),
                Status = active,
                StorageType = MetadataV2StorageType.RelationalTable,
                Locator = $"public.{TableName(layer.LayerId)}",
                StorageLayerId = layer.LayerId,
                Options = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("id"),
                    ["storageSrid"] = JsonSerializer.SerializeToElement(4326),
                    ["sourceBacked"] = JsonSerializer.SerializeToElement("true"),
                },
            }).ToArray(),
            Services = [new() { Metadata = new() { Id = ServiceId, Name = "Parcels" }, Status = active, Route = "/parcels" }],
            Publications = layers.Select(layer => new MetadataV2Layer
            {
                Metadata = new() { Id = $"publication.{layer.LayerId}", Name = TableName(layer.LayerId) },
                ServiceId = ServiceId,
                ResourceId = ResourceId(layer),
                StorageBindingId = BindingId(layer),
                Status = active,
                Identifier = new() { Value = layer.LayerId.ToString(CultureInfo.InvariantCulture), IsNumeric = true },
                PublicationType = MetadataV2LayerType.EsriFeatureLayer,
                IsPrimary = true,
            }).ToArray(),
        };
    }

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

    private sealed record LayerSource(int LayerId, Guid? ConnectionId = null);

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

        public void ElapseTimersUpTo(TimeSpan dueTime)
        {
            foreach (var timer in _timers.Where(timer => timer.DueTime <= dueTime).ToArray())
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

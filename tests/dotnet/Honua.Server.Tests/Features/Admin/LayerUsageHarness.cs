// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Server.Features.Admin.LayerUsage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

internal sealed record LayerUsageBackends
{
    public ILayerUsageStore Store { get; init; } = new InMemoryLayerUsageStore();

    public IReadOnlyList<IAuditSink> Sinks { get; init; } = [];
}

internal sealed class LayerUsageHarness : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly StaticOptionsMonitor _options;
    private readonly ILayerUsageStore _store;

    public LayerUsageHarness(LayerUsageOptions options, DateTimeOffset now, ILayerUsageStore? store = null)
        : this(options, now, new LayerUsageBackends { Store = store ?? new InMemoryLayerUsageStore() })
    {
    }

    public LayerUsageHarness(LayerUsageOptions options, DateTimeOffset now, LayerUsageBackends backends)
    {
        _options = new StaticOptionsMonitor(options);
        Clock = new ManualClock(now);
        _store = backends.Store;
        History = new LayerUsageHistory(_store, _options, Clock);
        _services = new ServiceCollection().AddSingleton(_store).AddSingleton(History).BuildServiceProvider();
        var dispatcher = new AuditExportDispatcher(
            new AuditExportDispatcherOptions { MaxRetries = 0 },
            DeadLetters,
            NullLogger<AuditExportDispatcher>.Instance);
        Exporter = new LayerUsageAuditSinkExporter(
            backends.Sinks, dispatcher, NullLogger<LayerUsageAuditSinkExporter>.Instance);
        var writer = new LayerUsageBatchWriter(_services.GetRequiredService<IServiceScopeFactory>(), Exporter, _options);
        Recorder = new LayerUsageRecorder(writer, Clock, NullLogger<LayerUsageRecorder>.Instance);
    }

    public bool SettingsAreUnreadable
    {
        set => _options.Unreadable = value;
    }

    public ManualClock Clock { get; }

    public static LayerUsageRecord Sample(DateTimeOffset timestamp, string layerId) => new()
    {
        Timestamp = timestamp,
        Protocol = "wms",
        Operation = "GetMap",
        LayerIds = [layerId],
        CallerId = "alice",
        StatusCode = 200,
        Bytes = 100,
        DurationMs = 12.5,
    };

    public InMemoryAuditDeadLetterStore DeadLetters { get; } = new();

    public LayerUsageAuditSinkExporter Exporter { get; }

    public LayerUsageRecorder Recorder { get; }

    public LayerUsageHistory History { get; }

    public LayerUsageSamplingMiddleware CreateMiddleware(RequestDelegate next) => new(next, Recorder, _options, Clock);

    public Task<LayerUsageRecord[]> ReadStoredAsync() => ReadAllAsync(_store);

    public async Task<LayerUsageRecord[]> ReadRecordedAsync()
    {
        await Recorder.FlushAsync(CancellationToken.None);
        return await ReadStoredAsync();
    }

    public async Task<LayerUsageRollupResponse> GetRollupAsync(DateTimeOffset? since = null)
    {
        await Recorder.FlushAsync(CancellationToken.None);
        return await History.GetRollupAsync(since, CancellationToken.None);
    }

    public async Task SweepAsync()
    {
        using var retention = new LayerUsageRetentionService(
            _services.GetRequiredService<IServiceScopeFactory>(),
            Clock,
            NullLogger<LayerUsageRetentionService>.Instance);
        await retention.SweepAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        Recorder.Dispose();
        Exporter.Dispose();
        await _services.DisposeAsync();
    }

    private static async Task<LayerUsageRecord[]> ReadAllAsync(ILayerUsageStore store)
    {
        var records = new List<LayerUsageRecord>();
        await foreach (var record in store.ReadAsync(new LayerUsageWindow(DateTimeOffset.MinValue, DateTimeOffset.MaxValue)))
        {
            records.Add(record);
        }

        return [.. records];
    }

    internal sealed class ManualClock(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow = utcNow;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => _utcNow.UtcTicks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(() => callback(state));
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        // Fires every running timer once, whatever its period.
        public void Advance(TimeSpan elapsed)
        {
            _utcNow += elapsed;
            ManualTimer[] timers;
            lock (_gate)
            {
                timers = [.. _timers];
            }

            Array.ForEach(timers, static timer => timer.Fire());
        }
    }

    private sealed class ManualTimer(Action callback) : ITimer
    {
        private bool _disposed;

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

    private sealed class StaticOptionsMonitor(LayerUsageOptions value) : IOptionsMonitor<LayerUsageOptions>
    {
        public bool Unreadable { get; set; }

        public LayerUsageOptions CurrentValue => Unreadable
            ? throw new InvalidOperationException("The settings could not be read.")
            : value;

        public LayerUsageOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<LayerUsageOptions, string?> listener) => null;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using Honua.Core.Features.Capabilities;
using Honua.Protocols.Ogc.Classic;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.OgcClassic.UnitTests;

public sealed class CapabilitiesLayerBuilderTests
{
    [UnitTest]
    public async Task TryBuildAsync_MetadataFails_RecordsOnlyLayerIdentityAndErrorClass()
    {
        var publicationId = Guid.NewGuid().ToString("N");
        var logger = new CapturingLogger();
        var samples = new List<(long Count, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == HonuaTelemetry.ServiceName &&
                instrument.Name == "honua.ogc.capabilities.omitted_layers")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (tags.ToArray().Any(tag => Equals(tag.Value, publicationId)))
            {
                samples.Add((value, tags.ToArray()));
            }
        });
        listener.Start();

        var result = await CapabilitiesLayerBuilder.TryBuildAsync(
            () => Task.FromException<string>(new IOException("private exception details")), publicationId, logger);

        Assert.Null(result);
        var sample = Assert.Single(samples);
        Assert.Equal(1, sample.Count);
        Assert.Collection(sample.Tags,
            tag => Assert.Equal(new KeyValuePair<string, object?>(HonuaTelemetry.Tags.LayerId, publicationId), tag),
            tag => Assert.Equal(new KeyValuePair<string, object?>("error.type", nameof(IOException)), tag));
        Assert.Equal($"OGC capabilities omitted layer {publicationId}: IOException", logger.Warning);
        Assert.Null(logger.Exception);
    }

    [UnitTest]
    public async Task TryBuildAsync_MetadataAvailable_ReturnsBuiltEntry()
    {
        var result = await CapabilitiesLayerBuilder.TryBuildAsync(
            () => Task.FromResult("healthy layer"), "healthy-publication", new CapturingLogger());

        Assert.Equal("healthy layer", result);
    }

    [UnitTest]
    public async Task TryBuildAsync_RequestCancelled_PropagatesCancellation()
    {
        var cancellation = new OperationCanceledException();

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            CapabilitiesLayerBuilder.TryBuildAsync(
                () => Task.FromException<string>(cancellation), "cancelled-publication", new CapturingLogger()));

        Assert.Same(cancellation, thrown);
    }

    [UnitTest]
    public async Task TryBuildAsync_OutOfMemory_PropagatesFailure()
    {
#pragma warning disable CA2201 // Inject a runtime failure to verify it escapes per-layer recovery.
        var failure = new OutOfMemoryException();
#pragma warning restore CA2201

        var thrown = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            CapabilitiesLayerBuilder.TryBuildAsync(
                () => Task.FromException<string>(failure), "failed-publication", new CapturingLogger()));

        Assert.Same(failure, thrown);
    }

    [UnitTest]
    public async Task TryBuildAsync_WithOmissionContext_RecordsSanitizedErrorClassAndTimestampOnly()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 20, 2, 30, 0, TimeSpan.Zero));
        var store = new InMemoryCapabilitiesOmissionStore(timeProvider: clock);
        var context = new CapabilitiesLayerOmissionContext
        {
            PublicationId = "pub-projected",
            ResourceId = "res-projected",
            Protocol = "WFS",
            Scope = "svc-extents",
            Logger = new CapturingLogger(),
            Store = store,
            TimeProvider = clock,
        };

        var result = await CapabilitiesLayerBuilder.TryBuildAsync(
            () => Task.FromException<string>(new InvalidOperationException("SECRET_SQL_PATH_/etc/passwd")),
            context);

        Assert.Null(result);
        var entries = await store.ListAsync(new CapabilitiesOmissionQuery());
        var entry = Assert.Single(entries);
        Assert.Equal("res-projected", entry.ResourceId);
        Assert.Equal("wfs", entry.Protocol);
        Assert.Equal("svc-extents", entry.Scope);
        Assert.Equal(nameof(InvalidOperationException), entry.ErrorClass);
        Assert.Equal(clock.GetUtcNow(), entry.ObservedAt);
        Assert.Equal(clock.GetUtcNow().Add(CapabilitiesOmissionStoreOptions.DefaultEntryTtl), entry.ExpiresAt);
    }

    [UnitTest]
    public async Task TryBuildAsync_OmissionStoreThrows_StillOmitsLayerAndNeverPropagatesStoreFailure()
    {
        var logger = new CapturingLogger();
        var context = new CapabilitiesLayerOmissionContext
        {
            PublicationId = "pub-projected",
            ResourceId = "res-projected",
            Protocol = "wms",
            Scope = "svc-extents",
            Logger = logger,
            Store = new ThrowingOmissionStore(),
        };

        var result = await CapabilitiesLayerBuilder.TryBuildAsync(
            () => Task.FromException<string>(new IOException("private details")),
            context);

        Assert.Null(result);
        Assert.Equal(2, logger.Warnings.Count);
        Assert.Equal("OGC capabilities omitted layer pub-projected: IOException", logger.Warnings[0]);
        Assert.Equal("OGC capabilities failed to record omission for protocol wms: InvalidOperationException", logger.Warnings[1]);
        Assert.DoesNotContain("private", string.Join("\n", logger.Warnings), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("store down", string.Join("\n", logger.Warnings), StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task TryBuildAsync_OmissionContextCancellationRequested_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var context = new CapabilitiesLayerOmissionContext
        {
            PublicationId = "pub-projected",
            ResourceId = "res-projected",
            Protocol = "wfs",
            Scope = "svc-extents",
            Logger = new CapturingLogger(),
            Store = new CancellingOmissionStore(),
            CancellationToken = cts.Token,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CapabilitiesLayerBuilder.TryBuildAsync(
                () => Task.FromException<string>(new IOException("boom")),
                context));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ThrowingOmissionStore : ICapabilitiesOmissionStore
    {
        public Task RecordAsync(CapabilitiesOmissionRecord omission, CancellationToken cancellationToken = default)
            => Task.FromException(new InvalidOperationException("store down secret"));

        public Task<IReadOnlyList<CapabilitiesOmissionEntry>> ListAsync(
            CapabilitiesOmissionQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CapabilitiesOmissionEntry>>([]);
    }

    private sealed class CancellingOmissionStore : ICapabilitiesOmissionStore
    {
        public Task RecordAsync(CapabilitiesOmissionRecord omission, CancellationToken cancellationToken = default)
            => Task.FromCanceled(cancellationToken);

        public Task<IReadOnlyList<CapabilitiesOmissionEntry>> ListAsync(
            CapabilitiesOmissionQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CapabilitiesOmissionEntry>>([]);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public string? Warning => Warnings.FirstOrDefault();
        public Exception? Exception { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
                Exception = exception;
            }
        }
    }
}

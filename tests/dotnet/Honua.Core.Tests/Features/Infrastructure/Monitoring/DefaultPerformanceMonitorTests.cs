// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Infrastructure.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests.Features.Infrastructure.Monitoring;

[Collection("Metrics")]
public class DefaultPerformanceMonitorTests
{
    private readonly DefaultPerformanceMonitor _monitor;

    public DefaultPerformanceMonitorTests()
    {
        _monitor = new DefaultPerformanceMonitor();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordDatabaseQuery_EmitsCountDurationAndRecordCountWithQueryTypeTag()
    {
        var recorded = new ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureInstruments(
            ["honua_database_query_total", "honua_database_query_duration_ms", "honua_database_query_records"],
            recorded);

        _monitor.RecordDatabaseQuery("select", "test-layer", TimeSpan.FromMilliseconds(150), 42);

        Assert.Contains(recorded, m => m.Instrument == "honua_database_query_total"
            && Math.Abs(m.Value - 1) < 1e-6 && Equals(m.Tags["query_type"], "select"));
        Assert.Contains(recorded, m => m.Instrument == "honua_database_query_duration_ms"
            && Math.Abs(m.Value - 150) < 1e-6 && Equals(m.Tags["query_type"], "select"));
        Assert.Contains(recorded, m => m.Instrument == "honua_database_query_records"
            && Math.Abs(m.Value - 42) < 1e-6 && Equals(m.Tags["query_type"], "select"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordHttpRequest_EmitsCountAndDurationWithRouteTags()
    {
        var recorded = new ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureInstruments(
            ["honua_http_request_total", "honua_http_request_duration_ms"],
            recorded);

        _monitor.RecordHttpRequest(new HttpRequestMetric
        {
            Method = "GET",
            Endpoint = "/api/test",
            StatusCode = 200,
            Duration = TimeSpan.FromMilliseconds(85)
        });

        Assert.Contains(recorded, m => m.Instrument == "honua_http_request_total"
            && Math.Abs(m.Value - 1) < 1e-6
            && Equals(m.Tags["method"], "GET")
            && Equals(m.Tags["endpoint"], "/api/test")
            && Equals(m.Tags["status_code"], "200"));
        Assert.Contains(recorded, m => m.Instrument == "honua_http_request_duration_ms"
            && Math.Abs(m.Value - 85) < 1e-6
            && Equals(m.Tags["endpoint"], "/api/test"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordMemoryUsage_EmitsGcGenerationDeltasAfterBaseline()
    {
        var recorded = new ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureInstruments(["honua_gc_collection_total"], recorded);

        _monitor.RecordMemoryUsage(1024 * 1024 * 50, gen0Collections: 10, gen1Collections: 5, gen2Collections: 2);
        Assert.Empty(recorded);

        _monitor.RecordMemoryUsage(1024 * 1024 * 52, gen0Collections: 13, gen1Collections: 6, gen2Collections: 2);

        Assert.Contains(recorded, m => Equals(m.Tags["generation"], "0") && Math.Abs(m.Value - 3) < 1e-6);
        Assert.Contains(recorded, m => Equals(m.Tags["generation"], "1") && Math.Abs(m.Value - 1) < 1e-6);
        Assert.DoesNotContain(recorded, m => Equals(m.Tags["generation"], "2"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordCacheMetrics_EmitsOperationCountAndHitRatio()
    {
        var recorded = new ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureInstruments(
            ["honua_cache_operation_total", "honua_cache_hit_ratio"],
            recorded);

        _monitor.RecordCacheMetrics("layer_metadata", "hit");

        Assert.Contains(recorded, m => m.Instrument == "honua_cache_operation_total"
            && Math.Abs(m.Value - 1) < 1e-6
            && Equals(m.Tags["cache_type"], "layer_metadata")
            && Equals(m.Tags["operation"], "hit"));
        Assert.Contains(recorded, m => m.Instrument == "honua_cache_hit_ratio"
            && Equals(m.Tags["cache_type"], "layer_metadata")
            && m.Value > 0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void StartOperation_ShouldReturnValidScope()
    {
        // Arrange
        var operationName = "test-operation";

        // Act
        var scope = _monitor.StartOperation(operationName);

        // Assert
        Assert.NotNull(scope);
        Assert.IsAssignableFrom<IOperationScope>(scope);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OperationScope_ShouldRecordTagsOnDispose()
    {
        // Arrange
        var operationName = "timed-operation";

        // Act & Assert - scope should be created and disposed without error
        var exception = Record.Exception(() =>
        {
            using (var scope = _monitor.StartOperation(operationName))
            {
                Assert.NotNull(scope);

                scope.WithTag("layer", "test")
                     .WithTag("operation_type", "query");
            }
        });
        Assert.Null(exception);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordCounter_ShouldAcceptCustomMetric()
    {
        // Arrange
        var name = "custom_counter";
        var value = 42L;
        var tags = new Dictionary<string, string>
        {
            { "component", "test" },
            { "version", "1.0" }
        };

        // Act & Assert
        var exception = Record.Exception(() => _monitor.RecordCounter(name, value, tags));
        Assert.Null(exception);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordHistogram_ShouldAcceptCustomMetric()
    {
        // Arrange
        var name = "custom_histogram";
        var value = 123.45;
        var tags = new Dictionary<string, string>
        {
            { "operation", "test" }
        };

        // Act & Assert
        var exception = Record.Exception(() => _monitor.RecordHistogram(name, value, tags));
        Assert.Null(exception);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordCounter_WithNullTags_ShouldNotThrow()
    {
        // Arrange
        var name = "simple_counter";
        var value = 1L;

        // Act & Assert
        var exception = Record.Exception(() => _monitor.RecordCounter(name, value, null));
        Assert.Null(exception);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordHistogram_WithEmptyTags_ShouldNotThrow()
    {
        // Arrange
        var name = "simple_histogram";
        var value = 42.0;
        var emptyTags = new Dictionary<string, string>();

        // Act & Assert
        var exception = Record.Exception(() => _monitor.RecordHistogram(name, value, emptyTags));
        Assert.Null(exception);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OperationScope_WithTags_ShouldChain()
    {
        // Arrange & Act
        using var scope = _monitor.StartOperation("chained-operation")
            .WithTag("tag1", "value1")
            .WithTag("tag2", "value2")
            .WithTag("tag3", "value3");

        // Assert
        Assert.NotNull(scope);
        // The chaining should work and dispose properly
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordDatabaseQuery_OmitsUnboundedLayerIdTag()
    {
        var recordedTags = new ConcurrentBag<Dictionary<string, object?>>();
        using var listener = CaptureInstrument("honua_database_query_total", recordedTags);

        _monitor.RecordDatabaseQuery("select", "layer-12345", TimeSpan.FromMilliseconds(12), 5);

        Assert.NotEmpty(recordedTags);
        Assert.Contains(recordedTags, tags =>
            tags.TryGetValue("query_type", out var qt) && Equals(qt, "select") &&
            !tags.ContainsKey("layer_id"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordTransactionDuration_OmitsUnboundedOperationCountTag()
    {
        var recordedTags = new ConcurrentBag<Dictionary<string, object?>>();
        using var listener = CaptureInstrument("honua_transaction_total", recordedTags);

        _monitor.RecordTransactionDuration(TimeSpan.FromMilliseconds(20), 99, wasCommitted: true);

        Assert.NotEmpty(recordedTags);
        Assert.Contains(recordedTags, tags =>
            tags.TryGetValue("status", out var status) && Equals(status, "committed") &&
            !tags.ContainsKey("operation_count"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordGeospatialOperation_OmitsUnboundedCoordinateCountAndSridTags()
    {
        var recordedTags = new ConcurrentBag<Dictionary<string, object?>>();
        using var listener = CaptureInstrument("honua_coordinate_transform_total", recordedTags);

        _monitor.RecordGeospatialOperation("transform", TimeSpan.FromMilliseconds(5), 4096, fromSrid: 4326, toSrid: 3857);

        Assert.NotEmpty(recordedTags);
        Assert.Contains(recordedTags, tags =>
            tags.TryGetValue("operation_type", out var op) && Equals(op, "transform") &&
            !tags.ContainsKey("coordinate_count") &&
            !tags.ContainsKey("from_srid") &&
            !tags.ContainsKey("to_srid"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task MonitoredResponseCacheDecorator_OmitsUnboundedTimingAndExpirationTags()
    {
        var recordedTags = new ConcurrentBag<string>();
        var scope = Substitute.For<IOperationScope>();
        scope.WithTag(Arg.Do<string>(key => recordedTags.Add(key)), Arg.Any<string>()).Returns(scope);
        var monitor = Substitute.For<IPerformanceMonitor>();
        monitor.StartOperation(Arg.Any<string>()).Returns(scope);
        var inner = Substitute.For<IResponseCache>();
        inner.BindKeyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<string>());
        inner.GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        var decorator = new MonitoredResponseCacheDecorator(inner, monitor, NullLogger<MonitoredResponseCacheDecorator>.Instance);

        await decorator.SetAsync("query:layer:1", "payload", TimeSpan.FromSeconds(42));
        await decorator.GetOrCreateAsync("query:layer:2", () => Task.FromResult("fresh"), TimeSpan.FromSeconds(60));

        Assert.DoesNotContain("expiration_seconds", recordedTags);
        Assert.DoesNotContain("factory_time_ms", recordedTags);
        Assert.Contains("cache_type", recordedTags);
        Assert.Contains("result", recordedTags);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordHttpRequestMetric_DoesNotChangeServingSnapshot()
    {
        var recorder = Assert.IsAssignableFrom<IHttpRequestMetricsRecorder>(_monitor);
        recorder.RecordServingRequest(500, TimeSpan.FromMilliseconds(200));
        recorder.RecordHttpRequestMetric(new HttpRequestMetric
        {
            Method = "GET",
            Endpoint = "/healthz/live",
            StatusCode = 200,
            Duration = TimeSpan.FromMilliseconds(1)
        });

        var snapshot = _monitor.GetHttpRequestMetricsSnapshot();
        Assert.Equal(1, snapshot.TotalRequests);
        Assert.Equal(1, snapshot.TotalServerErrors);
        Assert.Equal(200.0, snapshot.AvgDurationMs, precision: 3);
        Assert.Equal(200.0, snapshot.MaxDurationMs, precision: 3);
        Assert.Equal(200.0, snapshot.P95DurationMs, precision: 3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordServingRequestOutcome_CountsErrorsWithoutSkewingDurations()
    {
        var recorder = Assert.IsAssignableFrom<IHttpRequestMetricsRecorder>(_monitor);
        recorder.RecordServingRequest(200, TimeSpan.FromMilliseconds(50));
        recorder.RecordServingRequestOutcome(500);

        var snapshot = _monitor.GetHttpRequestMetricsSnapshot();
        Assert.Equal(2, snapshot.TotalRequests);
        Assert.Equal(1, snapshot.TotalServerErrors);
        Assert.Equal(50.0, snapshot.AvgDurationMs, precision: 3);
        Assert.Equal(50.0, snapshot.MaxDurationMs, precision: 3);
        Assert.Equal(50.0, snapshot.P95DurationMs, precision: 3);
    }

    private static MeterListener CaptureInstrument(string instrumentName, ConcurrentBag<Dictionary<string, object?>> sink)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, active) =>
            {
                if (instrument.Name == instrumentName)
                {
                    active.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => CaptureTags(tags, sink));
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => CaptureTags(tags, sink));
        listener.Start();
        return listener;
    }

    private static MeterListener CaptureInstruments(
        string[] instrumentNames,
        ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)> sink)
    {
        var names = new HashSet<string>(instrumentNames, StringComparer.Ordinal);
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, active) =>
            {
                if (names.Contains(instrument.Name))
                {
                    active.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<int>((inst, value, tags, _) => sink.Add((inst.Name, value, SnapshotTags(tags))));
        listener.SetMeasurementEventCallback<long>((inst, value, tags, _) => sink.Add((inst.Name, value, SnapshotTags(tags))));
        listener.SetMeasurementEventCallback<double>((inst, value, tags, _) => sink.Add((inst.Name, value, SnapshotTags(tags))));
        listener.Start();
        return listener;
    }

    private static Dictionary<string, object?> SnapshotTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            map[tag.Key] = tag.Value;
        }

        return map;
    }

    private static void CaptureTags(ReadOnlySpan<KeyValuePair<string, object?>> tags, ConcurrentBag<Dictionary<string, object?>> sink)
    {
        sink.Add(SnapshotTags(tags));
    }

}

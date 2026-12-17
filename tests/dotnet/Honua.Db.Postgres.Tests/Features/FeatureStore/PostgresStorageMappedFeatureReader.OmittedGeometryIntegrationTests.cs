// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTest]
    public async Task QueryAndStream_NonFiniteAndStoredNullGeometries_LogsAndCountsOnlyGuardOmissions()
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ALTER COLUMN geom TYPE geometry USING geom;
            INSERT INTO {_schema}.cities (objectid, geom, name) VALUES
                (3, NULL, 'stored null'),
                (4, ST_SetSRID(ST_MakePoint('NaN'::float8, 21.3), 4326), 'nan x'),
                (5, ST_SetSRID(ST_MakePoint(-157.8, 'Infinity'::float8), 4326), 'infinite y');
            """);

        var layerId = $"res-omitted-row-{Guid.NewGuid():N}";
        var metrics = new List<long>();
        using var listener = StartOmissionMetricListener(layerId, metrics);
        var logger = new OmissionCapturingLogger();
        var reader = CreateReader(logger: logger, resourceId: layerId);

        // Page limited to 4 leaves row 5 as a probe row, so only row 4 is served without geometry.
        var page = await reader.QueryPageAsync(1, new FeatureQuery { Limit = 4 });
        page.Items.Select(item => item.Id).Should().Equal(1, 2, 3, 4);
        page.HasMoreResults.Should().BeTrue();
        page.Items[0].Geometry.Should().NotBeNull();
        page.Items[1].Geometry.Should().NotBeNull();
        page.Items[2].Geometry.Should().BeNull("stored NULL geometry remains null");
        page.Items[3].Geometry.Should().BeNull("non-finite geometry is served without geometry");
        metrics.Should().Equal(1L);
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning &&
            entry.EventId.Id == 7146 &&
            entry.Message.Contains("1 feature(s)", StringComparison.Ordinal) &&
            entry.Message.Contains(layerId, StringComparison.Ordinal));

        // Streaming all 5 rows serves 2 guard-omitted geometries (rows 4 and 5) and ignores stored NULL (row 3).
        var streamed = new List<Feature>();
        await foreach (var feature in reader.StreamFeaturesAsync(1, new FeatureQuery()))
        {
            streamed.Add(feature);
        }

        streamed.Select(item => item.Id).Should().Equal(1, 2, 3, 4, 5);
        streamed[2].Geometry.Should().BeNull();
        streamed[3].Geometry.Should().BeNull();
        streamed[4].Geometry.Should().BeNull();
        metrics.Should().Equal(1L, 2L);
        logger.Entries.Should().HaveCount(2);
        logger.Entries[1].Message.Should().Contain("2 feature(s)").And.Contain(layerId).And.Contain("4326");

        // Reading only valid and stored-NULL rows emits no warning and no metric increment.
        var clean = await reader.QueryPageAsync(1, new FeatureQuery { ObjectIds = [1L, 3L], Limit = 10 });
        clean.Items.Should().HaveCount(2);
        clean.Items[1].Geometry.Should().BeNull();
        metrics.Should().Equal(1L, 2L);
        logger.Entries.Should().HaveCount(2);
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_NonFinitePointsAndStoredNull_LogsAndCountsOnlyOmittedPoints()
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ALTER COLUMN geom TYPE geometry USING geom;
            INSERT INTO {_schema}.cities (objectid, geom, name) VALUES
                (3, NULL, 'stored null'),
                (4, ST_SetSRID(ST_MakePoint('NaN'::float8, 21.3), 4326), 'nan x'),
                (5, ST_SetSRID(ST_GeomFromText('LINESTRING(-157.8 21.3,-156.3 20.8)'), 4326), 'line'),
                (6, ST_SetSRID(ST_MakePoint(-157.8, 'Infinity'::float8), 4326), 'infinite y');
            """);

        var layerId = $"res-omitted-raw-{Guid.NewGuid():N}";
        var metrics = new List<long>();
        using var listener = StartOmissionMetricListener(layerId, metrics);
        var logger = new OmissionCapturingLogger();
        var raw = CreateReader(logger: logger, resourceId: layerId).Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;

        // Limit 5 leaves row 6 (infinite y) as the unserved probe row; only row 4 is counted.
        var page = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 5, OutputSrid = 32604 });
        page.Items.Select(item => item.Id).Should().Equal(1, 2, 3, 4, 5);
        page.HasMoreResults.Should().BeTrue();
        page.Items.Take(2).Should().OnlyContain(item => item.X.HasValue && item.Y.HasValue);
        page.Items.Skip(2).Should().OnlyContain(item => item.X == null && item.Y == null);
        metrics.Should().Equal(1L);
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning &&
            entry.EventId.Id == 7146 &&
            entry.Message.Contains("1 feature(s)", StringComparison.Ordinal) &&
            entry.Message.Contains(layerId, StringComparison.Ordinal) &&
            entry.Message.Contains("32604", StringComparison.Ordinal));
    }

    private static MeterListener StartOmissionMetricListener(string expectedLayerId, List<long> recorded)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == FeatureGeometryOmissionMetrics.MeterName &&
                    instrument.Name == FeatureGeometryOmissionMetrics.OmittedCounterName)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == FeatureGeometryOmissionMetrics.LayerIdTag &&
                    string.Equals(tag.Value as string, expectedLayerId, StringComparison.Ordinal))
                {
                    lock (recorded)
                    {
                        recorded.Add(measurement);
                    }

                    break;
                }
            }
        });
        listener.Start();
        return listener;
    }

    private sealed class OmissionCapturingLogger : ILogger
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, eventId, formatter(state, exception)));
        }
    }
}

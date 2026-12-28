// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.ServiceDefaults;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed partial class SceneMetricsCardinalityTests
{
    private static readonly string[] ForbiddenFragments =
    [
        SentinelSceneId,
        SentinelTenant,
        SentinelToken,
        "signed.example.test",
        "X-Amz-Signature",
        "deadbeef",
        "tile.glb",
        "secret",
    ];

    private static readonly HashSet<string> AllowedLabelKeys = new(StringComparer.Ordinal)
    {
        "source_kind",
        "outcome",
        "limit",
        "state",
        "origin",
        "operation",
        "surface",
        "access_tier",
        "cache_outcome",
    };

    private static readonly HashSet<string> AllowedLabelValues = BuildAllowedLabelValues();

    private static void AssertLabelsWithinClosedVocabulary(IReadOnlyList<MetricObservation> observations)
    {
        observations.Should().NotBeEmpty();
        foreach (var observation in observations)
        {
            foreach (var (key, rawValue) in observation.Tags)
            {
                AllowedLabelKeys.Should().Contain(key, "instrument {0} used an unlisted label key", observation.Instrument);
                var value = rawValue.Should().BeOfType<string>().Subject;
                AllowedLabelValues.Should().Contain(
                    value,
                    "instrument {0} label '{1}' emitted '{2}', outside the closed enum vocabulary",
                    observation.Instrument,
                    key,
                    value);
                foreach (var forbidden in ForbiddenFragments)
                {
                    key.Should().NotContainEquivalentOf(forbidden);
                    value.Should().NotContainEquivalentOf(forbidden);
                }
            }
        }
    }

    private static HashSet<string> BuildAllowedLabelValues()
    {
        var values = new HashSet<string>(StringComparer.Ordinal) { "active", "superseded", "abandoned", "in_flight" };
        values.UnionWith(Enum.GetValues<SceneSourceKind>().Select(kind => kind.ToWireValue()));
        values.UnionWith(Enum.GetValues<SceneJobOutcome>().Select(outcome => outcome.ToWireValue()));
        values.UnionWith(Enum.GetValues<SceneLimit>().Select(limit => limit.ToWireValue()));
        values.UnionWith(Enum.GetValues<SceneValidationOutcome>().Select(SceneJobMetrics.ToWireValue));
        values.UnionWith(Enum.GetValues<SceneOriginKind>().Select(SceneDeliveryMetrics.ToWireValue));
        values.UnionWith(Enum.GetValues<SceneOriginOperation>().Select(SceneDeliveryMetrics.ToWireValue));
        values.UnionWith(Enum.GetValues<SceneOriginOutcome>().Select(SceneDeliveryMetrics.ToWireValue));
        values.UnionWith(Enum.GetValues<SceneDeliverySurface>().Select(SceneDeliveryMetrics.ToWireValue));
        values.UnionWith(Enum.GetValues<SceneAccessTier>().Select(SceneDeliveryMetrics.ToWireValue));
        values.UnionWith(Enum.GetValues<SceneCacheSurface>().Select(SceneDeliveryMetrics.ToWireValue));
        values.UnionWith(Enum.GetValues<SceneCacheOutcome>().Select(SceneDeliveryMetrics.ToWireValue));
        return values;
    }

    private readonly record struct MetricSampleValue(long LongValue, double DoubleValue);

    private sealed record MetricObservation(
        string Instrument,
        MetricSampleValue Value,
        IReadOnlyList<KeyValuePair<string, object?>> Tags);

    private sealed class SceneMetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<MetricObservation> _observations = [];

        public SceneMetricCapture()
        {
            _listener.InstrumentPublished = (instrument, self) =>
            {
                if (instrument.Meter == HonuaTelemetry.Meter
                    && instrument.Name.StartsWith("honua_scene_", StringComparison.Ordinal))
                {
                    self.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                Record(instrument, new MetricSampleValue(value, value), tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                Record(instrument, new MetricSampleValue(0, value), tags));
            _listener.Start();
        }

        public HashSet<string> Instruments { get; } = new(StringComparer.Ordinal);

        public void RecordObservableInstruments() => _listener.RecordObservableInstruments();

        public IReadOnlyList<MetricObservation> Snapshot()
        {
            lock (_observations)
            {
                return [.. _observations];
            }
        }

        public long SumLong(string instrument, params (string Key, string Value)[] expectedTags)
        {
            lock (_observations)
            {
                return _observations
                    .Where(obs => obs.Instrument == instrument
                        && expectedTags.All(expected => obs.Tags.Any(
                            tag => tag.Key == expected.Key && Equals(tag.Value, expected.Value))))
                    .Sum(obs => obs.Value.LongValue);
            }
        }

        public void Dispose() => _listener.Dispose();

        private void Record(
            Instrument instrument,
            MetricSampleValue value,
            ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copied = tags.ToArray();
            lock (_observations)
            {
                Instruments.Add(instrument.Name);
                _observations.Add(new MetricObservation(instrument.Name, value, copied));
            }
        }
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Honua.Scene.UnitTests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

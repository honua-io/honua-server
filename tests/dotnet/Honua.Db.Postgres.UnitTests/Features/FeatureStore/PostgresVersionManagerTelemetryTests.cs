// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.UnitTests.Features.FeatureStore;

public sealed class PostgresVersionManagerTelemetryTests
{
    [UnitTest]
    public void StartActivity_UsesCanonicalHonuaSourceAndTagsVersionContext()
    {
        Activity? captured = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, "Honua", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                if (string.Equals(activity.OperationName, "Version.Session.Start", StringComparison.Ordinal))
                {
                    captured = activity;
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var versionId = Guid.NewGuid();
        using (var activity = PostgresVersionManagerTelemetry.StartActivity("Version.Session.Start", versionId, "test_schema"))
        {
            activity.Should().NotBeNull();
        }

        captured.Should().NotBeNull();
        captured!.GetTagItem("honua.version.id").Should().Be(versionId.ToString());
        captured.GetTagItem("honua.version.service").Should().Be("test_schema");
    }

    [UnitTest]
    public void RecordMetrics_UsesCanonicalNamesAndLowCardinalityTags()
    {
        var measurements = new List<(string Name, double Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = CreateVersioningMeterListener(measurements);

        var op = $"unit_test_{Guid.NewGuid():N}";
        PostgresVersionManagerTelemetry.RecordOperation(new PostgresVersionManagerTelemetry.OperationMetric
        {
            Operation = op,
            Outcome = "ok",
            Duration = TimeSpan.FromMilliseconds(25),
            Mode = "edit",
        });
        PostgresVersionManagerTelemetry.RecordSessionsPurged(2);
        PostgresVersionManagerTelemetry.RecordSessionsPurged(0);
        PostgresVersionManagerTelemetry.RecordRowsRestored(3);
        PostgresVersionManagerTelemetry.RecordDifferencesReturned(4);
        listener.RecordObservableInstruments();

        AssertRecordedVersioningMetrics(measurements.ToArray(), op);
    }

    private static MeterListener CreateVersioningMeterListener(
        List<(string Name, double Value, KeyValuePair<string, object?>[] Tags)> measurements)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (string.Equals(instrument.Meter.Name, "Honua", StringComparison.Ordinal)
                    && instrument.Name.StartsWith("honua_versioning_", StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            lock (measurements)
            {
                measurements.Add((instrument.Name, value, tags.ToArray()));
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            lock (measurements)
            {
                measurements.Add((instrument.Name, value, tags.ToArray()));
            }
        });
        listener.Start();
        return listener;
    }

    private static void AssertRecordedVersioningMetrics(
        (string Name, double Value, KeyValuePair<string, object?>[] Tags)[] snapshot,
        string operation)
    {
        var opCount = snapshot.Should().ContainSingle(m =>
            m.Name == "honua_versioning_operations_total"
            && m.Tags.Any(t => t.Key == "operation" && Equals(t.Value, operation))).Subject;
        opCount.Value.Should().Be(1);
        opCount.Tags.Select(t => t.Key).Should().BeEquivalentTo(["operation", "outcome", "mode"]);

        var opDuration = snapshot.Should().ContainSingle(m =>
            m.Name == "honua_versioning_operation_duration_seconds"
            && m.Tags.Any(t => t.Key == "operation" && Equals(t.Value, operation))).Subject;
        opDuration.Value.Should().BeGreaterThanOrEqualTo(0.025);
        opDuration.Tags.Select(t => t.Key).Should().BeEquivalentTo(["operation", "outcome", "mode"]);

        snapshot.Where(m => m.Name == "honua_versioning_sessions_purged_total").Sum(m => m.Value).Should().BeGreaterThanOrEqualTo(2);
        snapshot.Where(m => m.Name == "honua_versioning_rows_restored_total").Sum(m => m.Value).Should().BeGreaterThanOrEqualTo(3);
        snapshot.Where(m => m.Name == "honua_versioning_differences_returned_total").Sum(m => m.Value).Should().BeGreaterThanOrEqualTo(4);
        snapshot.Where(m => m.Name.EndsWith("_total", StringComparison.Ordinal))
            .SelectMany(m => m.Tags.Select(t => t.Key))
            .Should().NotContain(["version_id", "owner", "honua.version.id"]);
    }

    [UnitTest]
    public void StructuredLogs_EmitExpectedEventIdsLevelsAndNoOwner()
    {
        var logger = new RecordingVersionLogger();
        EmitAllSampleLogs(logger, Guid.NewGuid());

        logger.Entries.Select(e => (e.EventId, e.Level)).Should().Equal(
            (7780, LogLevel.Information),
            (7781, LogLevel.Warning),
            (7782, LogLevel.Information),
            (7782, LogLevel.Information),
            (7783, LogLevel.Information),
            (7783, LogLevel.Information),
            (7784, LogLevel.Information),
            (7785, LogLevel.Information),
            (7786, LogLevel.Warning));
        logger.Entries.Should().OnlyContain(e => !e.Message.Contains("secret-owner", StringComparison.Ordinal));
    }

    private static void EmitAllSampleLogs(RecordingVersionLogger logger, Guid versionId)
    {
        var diff = new VersionDifferencesResult
        {
            FromMoment = 1,
            ToMoment = 12,
            Differences = ImmutableArray<VersionDifferenceFeature>.Empty,
            ExceededTransferLimit = false,
            TotalCount = 0,
        };
        var restored = new PostgresVersionManagerTelemetry.RowsRestoredEvent
        {
            VersionId = versionId,
            RequestedCount = 2,
            Result = new VersionRestoreRowsResult(1, 13, ImmutableArray<VersionRestoreRowOutcome>.Empty),
        };

        PostgresVersionManagerTelemetry.LogSessionStarted(logger, VersionSessionMode.Edit, CreateSampleSession(versionId));
        PostgresVersionManagerTelemetry.LogSessionLocked(logger, VersionSessionMode.Edit, versionId);
        PostgresVersionManagerTelemetry.LogSessionRemoved(logger, VersionSessionMode.Read, versionId);
        PostgresVersionManagerTelemetry.LogSessionStopNotFound(logger, VersionSessionMode.Read, versionId);
        PostgresVersionManagerTelemetry.LogLockPurgedForOwner(logger, versionId, 2);
        PostgresVersionManagerTelemetry.LogLockPurgedAll(logger, versionId, 1);
        PostgresVersionManagerTelemetry.LogDifferencesQueried(logger, versionId, diff);
        PostgresVersionManagerTelemetry.LogRowsRestored(logger, restored);
        PostgresVersionManagerTelemetry.LogRestoreRowsBlocked(logger, versionId, "locked");
    }

    private static VersionSessionInfo CreateSampleSession(Guid versionId) => new()
    {
        SessionId = Guid.NewGuid(),
        VersionId = versionId,
        Mode = VersionSessionMode.Edit,
        Owner = "secret-owner",
        AcquiredAt = DateTimeOffset.UtcNow,
        LastHeartbeatAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
        Moment = 12,
    };

    [UnitTest]
    public void StructuredLogs_NullLogger_NoOpsCleanly()
    {
        var versionId = Guid.NewGuid();
        var act = () =>
        {
            PostgresVersionManagerTelemetry.LogSessionLocked(null, VersionSessionMode.Edit, versionId);
            PostgresVersionManagerTelemetry.LogSessionRemoved(null, VersionSessionMode.Read, versionId);
            PostgresVersionManagerTelemetry.LogSessionStopNotFound(null, VersionSessionMode.Read, versionId);
            PostgresVersionManagerTelemetry.LogLockPurgedAll(null, versionId, 0);
            PostgresVersionManagerTelemetry.LogLockPurgedForOwner(null, versionId, 0);
            PostgresVersionManagerTelemetry.LogRestoreRowsBlocked(null, versionId, "access_denied");
        };

        act.Should().NotThrow();
    }

    private sealed class RecordingVersionLogger : ILogger
    {
        public List<(int EventId, LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((eventId.Id, logLevel, formatter(state, exception)));
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.UnitTests.Features.Infrastructure.Caching;

public sealed class PostgresCachedPlanHealerTests
{
    public static TheoryData<PostgresErrorSpec> NonPlanInvalidationCases =>
    [
        new() { SqlState = PostgresErrorCodes.UndefinedTable, MessageText = "relation does not exist" },
        new() { SqlState = PostgresErrorCodes.DeadlockDetected, MessageText = "deadlock detected" },
        new()
        {
            SqlState = PostgresErrorCodes.FeatureNotSupported,
            MessageText = "RDS Proxy currently doesn't support command-line options"
        },
        new()
        {
            SqlState = PostgresErrorCodes.FeatureNotSupported,
            MessageText = "cached plan must not change result type",
            File = "tablecmds.c",
            Routine = "ExecuteTruncate"
        }
    ];

    [UnitTest]
    public void IsCachedPlanInvalidation_RevalidateCachedQueryFromPlanCache_ReturnsTrue()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec
        {
            SqlState = PostgresErrorCodes.FeatureNotSupported,
            MessageText = "cached plan must not change result type",
            File = "plancache.c",
            Routine = "RevalidateCachedQuery"
        });

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeTrue();
    }

    [UnitTest]
    public void IsCachedPlanInvalidation_RevalidateCachedPlanLocalizedMessage_ReturnsTrue()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec
        {
            SqlState = PostgresErrorCodes.FeatureNotSupported,
            MessageText = "le plan en cache ne doit pas changer le type de resultat",
            File = "plancache.c",
            Routine = "RevalidateCachedPlan"
        });

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeTrue();
    }

    [UnitTest]
    public void IsCachedPlanInvalidation_SyntheticCachedPlanErrorWithoutRoutine_ReturnsTrue()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec
        {
            SqlState = PostgresErrorCodes.FeatureNotSupported,
            MessageText = "cached plan must not change result type"
        });

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(NonPlanInvalidationCases))]
    public void IsCachedPlanInvalidation_NonPlanInvalidationError_ReturnsFalse(PostgresErrorSpec spec)
    {
        var exception = CreatePostgresException(spec);

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeFalse();
    }

    [UnitTest]
    public void IsCachedPlanInvalidation_NestedFunctionErrorWithWhere_ReturnsFalse()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec
        {
            SqlState = PostgresErrorCodes.FeatureNotSupported,
            MessageText = "cached plan must not change result type",
            File = "plancache.c",
            Routine = "RevalidateCachedQuery",
            Where = "PL/pgSQL function custom_fn() line 3 at SQL statement"
        });

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeFalse();
    }

    [UnitTest]
    public void IsCachedPlanInvalidation_InternalQueryPresent_ReturnsFalse()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec
        {
            SqlState = PostgresErrorCodes.FeatureNotSupported,
            MessageText = "cached plan must not change result type",
            File = "plancache.c",
            Routine = "RevalidateCachedQuery",
            InternalQuery = "SELECT * FROM child_table"
        });

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeFalse();
    }

    [UnitTest]
    public void RecordPlanInvalidationHeal_IncrementsCacheStatistics()
    {
        using var cache = new PreparedStatementCache(
            Options.Create(new QueryCacheOptions()),
            NullLogger<PreparedStatementCache>.Instance);

        cache.GetStatistics().PlanInvalidationHeals.Should().Be(0);

        cache.RecordPlanInvalidationHeal();
        cache.RecordPlanInvalidationHeal();

        cache.GetStatistics().PlanInvalidationHeals.Should().Be(2);
    }

    [UnitTest]
    public void RecordHealOutcome_EmitsOpenTelemetryCounterWithTags()
    {
        var measurements = new List<(long Value, string? Operation, string? Outcome)>();
        using var listener = StartHealListener(measurements);

        PostgresCachedPlanHealer.RecordHealOutcome("unit_test_read", "healed");

        measurements.Should().Contain(m =>
            m.Value == 1 &&
            m.Operation == "unit_test_read" &&
            m.Outcome == "healed");
    }

    private static MeterListener StartHealListener(List<(long Value, string? Operation, string? Outcome)> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PostgresCachedPlanHealer.MeterName &&
                instrument.Name == PostgresCachedPlanHealer.HealCounterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            measurements.Add((measurement, FindTag(tags, "operation"), FindTag(tags, "outcome")));
        });
        listener.Start();
        return listener;
    }

    private static string? FindTag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == key)
            {
                return tag.Value?.ToString();
            }
        }

        return null;
    }

    public sealed record PostgresErrorSpec
    {
        public required string SqlState { get; init; }
        public required string MessageText { get; init; }
        public string? File { get; init; }
        public string? Routine { get; init; }
        public string? Where { get; init; }
        public string? InternalQuery { get; init; }
    }

    private static PostgresException CreatePostgresException(PostgresErrorSpec spec)
        => new(
            messageText: spec.MessageText,
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: spec.SqlState,
            internalQuery: spec.InternalQuery,
            where: spec.Where,
            file: spec.File,
            routine: spec.Routine);
}

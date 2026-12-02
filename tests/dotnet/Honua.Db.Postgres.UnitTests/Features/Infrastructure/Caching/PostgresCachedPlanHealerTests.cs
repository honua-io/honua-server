// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.UnitTests.Features.Infrastructure.Caching;

public sealed class PostgresCachedPlanHealerTests
{
    [Fact]
    public void IsCachedPlanInvalidation_RevalidateCachedQueryFromPlanCache_ReturnsTrue()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec(
            PostgresErrorCodes.FeatureNotSupported,
            "cached plan must not change result type",
            File: "plancache.c",
            Routine: "RevalidateCachedQuery"));

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsCachedPlanInvalidation_RevalidateCachedPlanLocalizedMessage_ReturnsTrue()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec(
            PostgresErrorCodes.FeatureNotSupported,
            "le plan en cache ne doit pas changer le type de resultat",
            File: "plancache.c",
            Routine: "RevalidateCachedPlan"));

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsCachedPlanInvalidation_SyntheticCachedPlanErrorWithoutRoutine_ReturnsTrue()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec(
            PostgresErrorCodes.FeatureNotSupported,
            "cached plan must not change result type"));

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeTrue();
    }

    [Theory]
    [InlineData(PostgresErrorCodes.UndefinedTable, "relation does not exist", null, null)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, "deadlock detected", null, null)]
    [InlineData(PostgresErrorCodes.FeatureNotSupported, "RDS Proxy currently doesn't support command-line options", null, null)]
    [InlineData(PostgresErrorCodes.FeatureNotSupported, "cached plan must not change result type", "tablecmds.c", "ExecuteTruncate")]
    public void IsCachedPlanInvalidation_NonPlanInvalidationError_ReturnsFalse(
        string sqlState,
        string messageText,
        string? file,
        string? routine)
    {
        var exception = CreatePostgresException(new PostgresErrorSpec(
            sqlState,
            messageText,
            File: file,
            Routine: routine));

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeFalse();
    }

    [Fact]
    public void IsCachedPlanInvalidation_NestedFunctionErrorWithWhere_ReturnsFalse()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec(
            PostgresErrorCodes.FeatureNotSupported,
            "cached plan must not change result type",
            File: "plancache.c",
            Routine: "RevalidateCachedQuery",
            Where: "PL/pgSQL function custom_fn() line 3 at SQL statement"));

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeFalse();
    }

    [Fact]
    public void IsCachedPlanInvalidation_InternalQueryPresent_ReturnsFalse()
    {
        var exception = CreatePostgresException(new PostgresErrorSpec(
            PostgresErrorCodes.FeatureNotSupported,
            "cached plan must not change result type",
            File: "plancache.c",
            Routine: "RevalidateCachedQuery",
            InternalQuery: "SELECT * FROM child_table"));

        PostgresCachedPlanHealer.IsCachedPlanInvalidation(exception).Should().BeFalse();
    }

    [Fact]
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

    [Fact]
    public void RecordHealOutcome_EmitsOpenTelemetryCounterWithTags()
    {
        var measurements = new List<(long Value, string? Operation, string? Outcome)>();
        using var listener = new MeterListener();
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
            string? operation = null;
            string? outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "operation")
                {
                    operation = tag.Value?.ToString();
                }
                else if (tag.Key == "outcome")
                {
                    outcome = tag.Value?.ToString();
                }
            }

            measurements.Add((measurement, operation, outcome));
        });
        listener.Start();

        PostgresCachedPlanHealer.RecordHealOutcome("unit_test_read", "healed");

        measurements.Should().Contain(m =>
            m.Value == 1 &&
            m.Operation == "unit_test_read" &&
            m.Outcome == "healed");
    }

    private sealed record PostgresErrorSpec(
        string SqlState,
        string MessageText,
        string? File = null,
        string? Routine = null,
        string? Where = null,
        string? InternalQuery = null);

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

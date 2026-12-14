// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Npgsql;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class AlertEvaluationLeaderHandoffQualificationTests
{
    private static readonly TimeSpan PostExpiryHandoffBudget = TimeSpan.FromSeconds(2);

    private static async Task AssertHandoffTimingOnDatabaseClockAsync(
        NpgsqlDataSource dataSource,
        HandoffTimingExpectation expectation,
        long generation)
    {
        // Compare PostgreSQL timestamps on the database clock so handoff bounds verify lease
        // safety and liveness without host/container clock skew or sub-100ms CI scheduling jitter.
        expectation.LeaseBeforePublish.Should().NotBeNull("a leader lease must exist while handoff is tested");
        var leaseSnapshot = expectation.LeaseBeforePublish!;
        var handoffEvaluatedAt = await ReadEventEvaluatedAtAsync(dataSource, generation);

        if (string.Equals(leaseSnapshot.OwnerId, expectation.PreviousLeaderId, StringComparison.Ordinal))
        {
            handoffEvaluatedAt.Should().BeOnOrAfter(
                leaseSnapshot.ExpiresAt,
                "the successor must not take over before the paused leader's lease expires");
            var handoffWindowStart = expectation.PublishedAt > leaseSnapshot.ExpiresAt
                ? expectation.PublishedAt
                : leaseSnapshot.ExpiresAt;
            handoffEvaluatedAt.Should().BeOnOrBefore(
                handoffWindowStart + PostExpiryHandoffBudget,
                "the successor must take over promptly after the paused leader's lease expires");
            return;
        }

        leaseSnapshot.OwnerId.Should().Be(
            expectation.SuccessorId,
            "only the follower may hold leadership if the paused leader's lease already expired before inspection");
        handoffEvaluatedAt.Should().BeOnOrBefore(
            expectation.PublishedAt + PostExpiryHandoffBudget,
            "the already-promoted successor must evaluate the generation promptly after publish");
    }

    private static async Task<LeaseSnapshot?> ReadLeaseSnapshotAsync(NpgsqlDataSource dataSource, string leaseKey)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT owner_id, expires_at
            FROM honua.leases
            WHERE lease_key = @lease_key;
            """,
            connection);
        command.Parameters.AddWithValue("lease_key", leaseKey);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new LeaseSnapshot(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static async Task<DateTimeOffset> ReadEventEvaluatedAtAsync(NpgsqlDataSource dataSource, long generation)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT evaluated_at
            FROM public.alert_eval_qualification_event
            WHERE generation = @generation;
            """,
            connection);
        command.Parameters.AddWithValue("generation", generation);
        var evaluatedAt = await command.ExecuteScalarAsync();
        return evaluatedAt switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            _ => throw new InvalidOperationException($"Generation {generation} event was not recorded."),
        };
    }

    private sealed record LeaseSnapshot(string OwnerId, DateTimeOffset ExpiresAt);

    private sealed record HandoffTimingExpectation
    {
        public required LeaseSnapshot? LeaseBeforePublish { get; init; }

        public required DateTimeOffset PublishedAt { get; init; }

        public required string PreviousLeaderId { get; init; }

        public required string SuccessorId { get; init; }
    }
}

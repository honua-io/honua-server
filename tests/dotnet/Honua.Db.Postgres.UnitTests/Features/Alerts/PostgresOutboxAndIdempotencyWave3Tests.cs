// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Mobile.FieldCollection.Domain;
using Honua.Db.Postgres.Features.Alerts;
using Honua.Db.Postgres.Features.Mobile.FieldCollection;

namespace Honua.Db.Postgres.Tests.Features.Alerts;

[Trait("Tier", "Fast")]
public sealed class PostgresOutboxAndIdempotencyWave3Tests
{
    // -------------------------------------------------------------------------
    // CONC-6: IAlertAuditOutbox.RecordAttemptFailureAsync is fenced by claimToken
    // -------------------------------------------------------------------------

    [Fact]
    public void IAlertAuditOutbox_RecordAttemptFailureAsync_RequiresClaimTokenParameter()
    {
        var method = typeof(IAlertAuditOutbox).GetMethod(nameof(IAlertAuditOutbox.RecordAttemptFailureAsync));
        method.Should().NotBeNull();

        var parameters = method!.GetParameters();
        parameters.Should().HaveCount(5);
        parameters[0].ParameterType.Should().Be<long>();
        parameters[1].ParameterType.Should().Be<Guid>();
        parameters[1].Name.Should().Be("claimToken");
    }

    // -------------------------------------------------------------------------
    // CONC-7: FieldCollection sync push request fingerprint verification
    // -------------------------------------------------------------------------

    [Fact]
    public void FieldCollectionPush_ComputeRequestFingerprint_CanonicalizesJsonAndDetectsDifferences()
    {
        var baseRequest = new FieldCollectionPushRequest
        {
            ChangeId = "ch-1",
            FeatureId = "feat-1",
            LayerId = 1,
            Operation = FieldCollectionChangeOperation.Update,
            BaseVersion = 3,
            FeaturePayloadJson = """{"type":"Feature","properties":{"b":2,"a":1}}"""
        };
        var equivalentReordered = baseRequest with
        {
            FeaturePayloadJson = """{ "properties": { "a": 1, "b": 2 }, "type": "Feature" }"""
        };

        var fpBase = PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(baseRequest);
        var fpReordered = PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(equivalentReordered);
        fpReordered.Should().Be(fpBase);

        PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(baseRequest with { FeatureId = "feat-2" })
            .Should().NotBe(fpBase);
        PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(baseRequest with { LayerId = 2 })
            .Should().NotBe(fpBase);
        PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(baseRequest with { Operation = FieldCollectionChangeOperation.Delete, FeaturePayloadJson = null })
            .Should().NotBe(fpBase);
        PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(baseRequest with { BaseVersion = 4 })
            .Should().NotBe(fpBase);
        PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(baseRequest with { FeaturePayloadJson = """{"type":"Feature","properties":{"a":1,"b":99}}""" })
            .Should().NotBe(fpBase);
    }

    [Fact]
    public void FieldCollectionPush_EnsureMatchingIdempotencyRecord_ReplaysExactAndRejectsMismatches()
    {
        var originalRequest = new FieldCollectionPushRequest
        {
            ChangeId = "ch-1",
            FeatureId = "feat-1",
            LayerId = 1,
            Operation = FieldCollectionChangeOperation.Update,
            BaseVersion = 2,
            FeaturePayloadJson = """{"properties":{"status":"open"}}"""
        };
        var storedResult = new FieldCollectionPushResult
        {
            ChangeId = "ch-1",
            Outcome = FieldCollectionPushOutcome.Applied,
            ServerGeneration = 10,
            Version = 3
        };
        var originalFingerprint = PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(originalRequest);
        var storedJson = PostgresFieldCollectionSyncStore.SerializeIdempotencyResponse(storedResult, originalFingerprint);

        // Deserializes cleanly into FieldCollectionPushResult despite the embedded RequestFingerprint.
        var roundTripped = JsonSerializer.Deserialize(
            storedJson, FieldCollectionSyncStoreJsonContext.Default.FieldCollectionPushResult);
        roundTripped.Should().BeEquivalentTo(storedResult);

        // Matching replay succeeds (even with reordered JSON whitespace).
        var replayRequest = originalRequest with { FeaturePayloadJson = """{ "properties" : { "status" : "open" } }""" };
        var replayFingerprint = PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(replayRequest);
        var matchingAct = () => PostgresFieldCollectionSyncStore.EnsureMatchingIdempotencyRecord(
            replayRequest, replayFingerprint, originalRequest.FeatureId, originalRequest.LayerId, originalRequest.Operation, storedJson);
        matchingAct.Should().NotThrow();

        // Differing payload, featureId, layerId, operation, or baseVersion throws ResourceConflictException.
        FieldCollectionPushRequest[] mismatchedRequests =
        [
            originalRequest with { FeatureId = "feat-other" },
            originalRequest with { LayerId = 99 },
            originalRequest with { Operation = FieldCollectionChangeOperation.Insert },
            originalRequest with { BaseVersion = 99 },
            originalRequest with { FeaturePayloadJson = """{"properties":{"status":"closed"}}""" }
        ];

        foreach (var mismatch in mismatchedRequests)
        {
            var mismatchFingerprint = PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(mismatch);
            var act = () => PostgresFieldCollectionSyncStore.EnsureMatchingIdempotencyRecord(
                mismatch, mismatchFingerprint, originalRequest.FeatureId, originalRequest.LayerId, originalRequest.Operation, storedJson);
            act.Should().Throw<ResourceConflictException>();
        }

        // Legacy rows without RequestFingerprint still validate (feature_id, layer_id, operation).
        var legacyJson = JsonSerializer.Serialize(
            storedResult, FieldCollectionSyncStoreJsonContext.Default.FieldCollectionPushResult);
        var legacyMatch = () => PostgresFieldCollectionSyncStore.EnsureMatchingIdempotencyRecord(
            originalRequest, originalFingerprint, originalRequest.FeatureId, originalRequest.LayerId, originalRequest.Operation, legacyJson);
        legacyMatch.Should().NotThrow();

        var legacyMismatch = () => PostgresFieldCollectionSyncStore.EnsureMatchingIdempotencyRecord(
            originalRequest with { FeatureId = "feat-other" },
            PostgresFieldCollectionSyncStore.ComputeRequestFingerprint(originalRequest with { FeatureId = "feat-other" }),
            originalRequest.FeatureId,
            originalRequest.LayerId,
            originalRequest.Operation,
            legacyJson);
        legacyMismatch.Should().Throw<ResourceConflictException>();
    }

    // -------------------------------------------------------------------------
    // CONC-7: PostgresAlertLifecycleStore idempotency parameter verification
    // -------------------------------------------------------------------------

    [Fact]
    public void AlertLifecycleStore_EnsureMatchingIdempotentCommand_ReplaysIdenticalAndRejectsMismatchedParameters()
    {
        var suppressUntil = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        var original = new AlertLifecycleCommand
        {
            EventId = 42,
            Action = AlertLifecycleAction.Suppress,
            Actor = "alice",
            Note = "maintenance window",
            SuppressUntil = suppressUntil,
            OccurredAt = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero),
            CorrelationId = "corr-1",
            IdempotencyKey = "42:alert.suppress:k1"
        };

        var storedDetails = PostgresAlertLifecycleStore.ResolveStoredDetails(original);
        var existingIntent = new AlertAuditOutboxEntry
        {
            OutboxId = 1,
            EventId = original.EventId,
            Action = original.AuditAction,
            Actor = original.Actor,
            Note = original.Note,
            Details = storedDetails,
            CorrelationId = original.CorrelationId,
            IdempotencyKey = original.IdempotencyKey,
            OccurredAt = original.OccurredAt
        };

        // Retrying with the same logical parameters (even with a newer clock / correlation ID / equivalent UTC offset) succeeds.
        var equivalentRetry = original with
        {
            OccurredAt = original.OccurredAt.AddMinutes(5),
            CorrelationId = "corr-2",
            SuppressUntil = suppressUntil.ToOffset(TimeSpan.FromHours(2))
        };
        var matchingAct = () => PostgresAlertLifecycleStore.EnsureMatchingIdempotentCommand(existingIntent, equivalentRetry);
        matchingAct.Should().NotThrow();

        // Reusing the same idempotency key with different suppressUntil, note, actor, action, or eventId throws ResourceConflictException.
        AlertLifecycleCommand[] mismatchedCommands =
        [
            original with { SuppressUntil = suppressUntil.AddHours(24) },
            original with { Note = "different note" },
            original with { Actor = "bob" },
            original with { Action = AlertLifecycleAction.Acknowledge, SuppressUntil = null },
            original with { EventId = 99 }
        ];

        foreach (var mismatch in mismatchedCommands)
        {
            var act = () => PostgresAlertLifecycleStore.EnsureMatchingIdempotentCommand(existingIntent, mismatch);
            act.Should().Throw<ResourceConflictException>();
        }
    }
}

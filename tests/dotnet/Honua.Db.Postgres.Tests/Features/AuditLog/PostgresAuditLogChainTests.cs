// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Honua.Core.Features.AuditLog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.AuditLog;

[Collection("Database")]
public sealed partial class PostgresAuditLogChainTests(PostgresFixture fixture)
{
    [Fact]
    public void VerifierResolution_AfterInvalidReload_KeepsStartupKey()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua_test;Username=honua",
                ["AuditLog:ChainVerification:Key"] = Convert.ToBase64String(ChainKey),
            }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSqlServices(configuration, TestCoreSchemaMigrations.Manifest);
        services.AddSingleton(Substitute.For<IAdoNetDatabaseConnectionProvider>());
        using var provider = services.BuildServiceProvider();
        using var first = provider.CreateScope();
        first.ServiceProvider.GetRequiredService<IAuditLogIntegrityVerifier>();

        configuration["AuditLog:ChainVerification:Key"] = "invalid-base64";
        configuration.Reload();

        using var second = provider.CreateScope();
        second.ServiceProvider.GetRequiredService<IAuditLogIntegrityVerifier>();
        second.ServiceProvider.GetRequiredService<AuditChainKeySnapshot>().Key.ToArray().Should().Equal(ChainKey);
    }

    [IntegrationTest]
    public async Task RecordAsync_BuildsLinkedHashChain_AndVerifies()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);

            for (var i = 0; i < 3; i++)
            {
                await sink.RecordAsync(Event($"corr-{i}", $"action.{i}"));
            }

            var rows = await ReadChainAsync(schema);
            rows.Should().HaveCount(3);

            // Genesis row has no predecessor; every later row links to the prior
            // row's entry_hash.
            rows[0].PrevHash.Should().BeNull();
            rows[1].PrevHash.Should().Be(rows[0].EntryHash);
            rows[2].PrevHash.Should().Be(rows[1].EntryHash);
            rows.Select(r => r.EntryHash).Should().OnlyHaveUniqueItems();

            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeTrue();
            report.RowsChecked.Should().Be(3);
            report.UnhashedRows.Should().Be(0);
            report.FirstBrokenAuditId.Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_DetectsTampering_WhenRowMutatedBypassingRules()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);
            await sink.RecordAsync(Event("corr-a", "auth.success"));
            await sink.RecordAsync(Event("corr-b", "auth.success"));

            (await KeyedVerifier(schema).VerifyAsync()).Verified.Should().BeTrue();

            // Simulate a privileged tamper that bypassed the append-only rules:
            // drop the rule, mutate the action of the first row, restore the rule.
            await ExecuteAsync(schema, $"""
                DROP RULE audit_log_no_update ON "{schema}".audit_log;
                UPDATE "{schema}".audit_log SET action = 'forged'
                    WHERE audit_id = (SELECT MIN(audit_id) FROM "{schema}".audit_log);
                CREATE RULE audit_log_no_update AS ON UPDATE TO "{schema}".audit_log DO INSTEAD NOTHING;
                """);

            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeFalse("the entry_hash no longer matches the mutated row");
            report.FirstBrokenAuditId.Should().NotBeNull();
            report.FailureReason.Should().Contain("entry_hash");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_RejectsMissingHash_AfterAHashedRow()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema);
            await sink.RecordAsync(Event("corr-a", "auth.failure"));

            // A later row with no hash. Leading unhashed rows (written before the
            // chain existed) stay acceptable; a gap after the chain has started does not.
            await ExecuteAsync(schema, $$"""
                INSERT INTO "{{schema}}".audit_log (
                    timestamp, event_type, actor, actor_type, resource_type, resource_id,
                    action, outcome, correlation_id, remote_ip, user_agent, details,
                    prev_hash, entry_hash)
                VALUES (
                    NOW(), 'Authentication', 'user-1', 'UserId', 'session', '/sharing/rest/generateToken',
                    'auth.token.issue', 'Failure', 'corr-suffix', '10.0.0.1', 'agent/1.0', '{}',
                    NULL, NULL);
                """);

            var report = await Verifier(schema).VerifyAsync();
            report.Verified.Should().BeFalse("a missing hash after a hashed row is not a legacy prefix");
            report.FailureReason.Should().Contain("unhashed");
            report.RowsChecked.Should().Be(2);
            report.UnhashedRows.Should().Be(0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    // Replays the demo history behind the gap attestation: a hashing release wrote rows,
    // a rollback to a pre-hash-chain release appended unhashed rows, the hashing release
    // came back and started a new chain (its tail read found no hash), then the chain key
    // was activated.
    private async Task WriteDowngradeHistoryAsync(string schema)
    {
        var first = await InsertUnnumberedRowAsync(schema, new UnnumberedRow("corr-1", new DateTimeOffset(2026, 7, 5, 22, 0, 0, TimeSpan.Zero), Previous: null));
        await InsertUnnumberedRowAsync(schema, new UnnumberedRow("corr-2", new DateTimeOffset(2026, 7, 5, 22, 1, 0, TimeSpan.Zero), first));

        // The pre-hash-chain writer's INSERT names no hash columns.
        for (var i = 3; i <= 4; i++)
        {
            await ExecuteAsync(schema, $$"""
                INSERT INTO "{{schema}}".audit_log (
                    timestamp, event_type, actor, actor_type, resource_type, resource_id,
                    action, outcome, correlation_id, remote_ip, user_agent, details)
                VALUES (
                    NOW(), 'Authentication', 'user-1', 'UserId', 'http', '/api/v1/admin/x',
                    'auth.success', 'Success', 'corr-{{i}}', '10.0.0.1', 'agent/1.0', '{}');
                """);
        }

        // The returning legacy writer read the unhashed tail and started a new chain.
        await InsertUnnumberedRowAsync(schema, new UnnumberedRow("corr-5", new DateTimeOffset(2026, 7, 5, 23, 1, 0, TimeSpan.Zero), Previous: null));

        await KeyedSink(schema).RecordAsync(Event("corr-6", "auth.success"));
    }

    private sealed record UnnumberedRow(string CorrelationId, DateTimeOffset At, string? Previous)
    {
        public byte[]? Key { get; init; }
    }

    // Rows from a release that hashed rows but did not number them.
    private async Task<string> InsertUnnumberedRowAsync(string schema, UnnumberedRow row)
    {
        var (correlationId, at, previous) = row;
        var entry = new AuditEntryHashInput
        {
            PreviousHash = previous,
            Timestamp = at,
            EventType = AuditEventType.Authentication,
            Actor = "user-1",
            ActorType = AuditActorType.UserId,
            ResourceType = "http",
            ResourceId = "/api/v1/admin/x",
            Action = "auth.success",
            Outcome = AuditOutcome.Success,
            CorrelationId = correlationId,
            RemoteIp = "10.0.0.1",
            UserAgent = "agent/1.0",
            Details = "{}",
        };
        var hash = row.Key is null ? AuditEntryHasher.ComputeEntryHash(entry) : AuditEntryHasher.ComputeEntryMac(row.Key, entry);
        var previousLiteral = previous is null ? "NULL" : $"'{previous}'";
        var timestamp = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        await ExecuteAsync(schema, $$"""
            INSERT INTO "{{schema}}".audit_log (
                timestamp, event_type, actor, actor_type, resource_type, resource_id,
                action, outcome, correlation_id, remote_ip, user_agent, details, prev_hash, entry_hash)
            VALUES (
                '{{timestamp}}', 'Authentication', 'user-1', 'UserId', 'http', '/api/v1/admin/x',
                'auth.success', 'Success', '{{correlationId}}', '10.0.0.1', 'agent/1.0', '{}', {{previousLiteral}}, '{{hash}}');
            """);
        return hash;
    }

    private PostgresAuditChainGapAttestor Attestor(string schema, byte[] key)
        => new(
            Provider(schema),
            new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema, key),
            new PostgresAuditLogIntegrityVerifier(Provider(schema), schema, key),
            schema,
            key);

    private static AuditChainGapAttestationRequest GapRequest(long gapFirst) => new()
    {
        GapFirstAuditId = gapFirst,
        Reason = "rolled back to a pre-hash-chain release",
        Actor = "operator-1",
        CorrelationId = "corr-attest",
    };

    [IntegrationTest]
    public async Task AttestGap_AfterDowngrade_AppendsKeyedDeclarationAndChainVerifies()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await WriteDowngradeHistoryAsync(schema);

            var before = await KeyedVerifier(schema).VerifyAsync();
            before.Verified.Should().BeFalse();
            before.FirstBrokenAuditId.Should().Be(3);

            var outcome = await Attestor(schema, ChainKey).AttestAsync(GapRequest(3));

            outcome.Status.Should().Be(AuditChainGapAttestationStatus.Attested, outcome.Detail);
            outcome.Attestation!.AnchorAuditId.Should().Be(2);
            outcome.Attestation.GapLastAuditId.Should().Be(4);
            outcome.Attestation.GapRowCount.Should().Be(2);
            outcome.Attestation.ResumeAuditId.Should().Be(5);
            outcome.Attestation.ResumePreviousHash.Should().BeNull();
            outcome.Attestation.AttestationAuditId.Should().Be(7);
            outcome.Report!.Verified.Should().BeTrue(outcome.Report.FailureReason);
            outcome.Report.AttestedGapRows.Should().Be(2);

            // The gap rows keep no hash: nothing was rewritten.
            var rows = await ReadChainAsync(schema);
            rows.Count(row => row.EntryHash is null).Should().Be(2);

            await KeyedSink(schema).RecordAsync(Event("corr-8", "auth.success"));
            (await KeyedVerifier(schema).VerifyAsync()).Verified.Should().BeTrue();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task AttestGap_WithoutChainKey_IsRefusedAndWritesNothing()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await WriteDowngradeHistoryAsync(schema);

            var outcome = await Attestor(schema, []).AttestAsync(GapRequest(3));

            outcome.Status.Should().Be(AuditChainGapAttestationStatus.KeyNotConfigured);
            (await ReadChainAsync(schema)).Should().HaveCount(6);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task AttestGap_NotAtTheFirstFailure_IsRefusedAndWritesNothing()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await WriteDowngradeHistoryAsync(schema);

            var outcome = await Attestor(schema, ChainKey).AttestAsync(GapRequest(4));

            outcome.Status.Should().Be(AuditChainGapAttestationStatus.Refused);
            outcome.Detail.Should().Contain("audit_id 3");
            (await ReadChainAsync(schema)).Should().HaveCount(6);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_ForgedUnkeyedGapAttestation_DoesNotExcuseTheGap()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await WriteDowngradeHistoryAsync(schema);
            var chain = await ReadChainAsync(schema);
            var forged = new AuditChainGapAttestation
            {
                AnchorAuditId = 2,
                AnchorEntryHash = chain[1].EntryHash!,
                GapFirstAuditId = 3,
                GapLastAuditId = 4,
                GapRowCount = 2,
                ResumeAuditId = 5,
                Reason = "forged without the key",
            };

            // Simulate an attacker with raw SQL INSERT appending an unkeyed SHA-256 attestation row.
            await InsertLegacyRowAsync(schema, BuildForgedAttestationEvent(forged), chain[^1].EntryHash!);

            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeFalse();
            report.FirstBrokenAuditId.Should().Be(7);
            report.FailureReason.Should().Contain("gap attestation");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static AuditEvent BuildForgedAttestationEvent(AuditChainGapAttestation forged)
        => Event("corr-forged", AuditChainGapAttestation.Action) with
        {
            Timestamp = new DateTimeOffset(2026, 7, 5, 23, 5, 0, TimeSpan.Zero),
            EventType = AuditEventType.AdminAction,
            ResourceType = AuditChainGapAttestation.ResourceType,
            ResourceId = forged.ResourceId,
            Outcome = AuditOutcome.Success,
            Details = forged.ToDetails(),
        };

    private async Task<string> InsertLegacyRowAsync(string schema, AuditEvent auditEvent, string? previousHash)
    {
        var hash = AuditEntryHasher.ComputeEntryHash(
            previousHash, auditEvent.Timestamp, auditEvent.EventType, auditEvent.Actor, auditEvent.ActorType,
            auditEvent.ResourceType, auditEvent.ResourceId, auditEvent.Action, auditEvent.Outcome,
            auditEvent.CorrelationId, auditEvent.RemoteIp, auditEvent.UserAgent, auditEvent.Details);
        var ts = auditEvent.Timestamp.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var escapedDetails = auditEvent.Details.Replace("'", "''", StringComparison.Ordinal);
        var prevSql = previousHash is null ? "NULL" : $"'{previousHash}'";
        var resourceIdSql = auditEvent.ResourceId is null ? "NULL" : $"'{auditEvent.ResourceId}'";
        await ExecuteAsync(schema, $$"""
            INSERT INTO "{{schema}}".audit_log (
                timestamp, event_type, actor, actor_type, resource_type, resource_id,
                action, outcome, correlation_id, remote_ip, user_agent, details, prev_hash, entry_hash)
            VALUES (
                '{{ts}}', '{{auditEvent.EventType}}', '{{auditEvent.Actor}}', '{{auditEvent.ActorType}}',
                '{{auditEvent.ResourceType}}', {{resourceIdSql}}, '{{auditEvent.Action}}', '{{auditEvent.Outcome}}',
                '{{auditEvent.CorrelationId}}', '{{auditEvent.RemoteIp}}', '{{auditEvent.UserAgent}}',
                '{{escapedDetails}}', {{prevSql}}, '{{hash}}');
            """);
        return hash;
    }

    [IntegrationTest]
    public async Task RecordAsync_WithoutKeyAfterKeyedRow_RefusesSilentDowngrade()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await KeyedSink(schema).RecordAsync(Event("corr-keyed", "auth.success"));

            var unkeyed = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema);
            var dropped = await unkeyed.RecordAsync(Event("corr-unkeyed", "auth.failure"));

            dropped.Should().BeNull("an unkeyed writer must refuse to append to a keyed audit chain");
            (await ReadChainAsync(schema)).Should().HaveCount(1);
            (await KeyedVerifier(schema).VerifyAsync()).Verified.Should().BeTrue();
            (await new PostgresAuditChainKeyStateProbe(Provider(schema), schema).HasKeyedRowsAsync()).Should().BeTrue();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task AttestGap_AfterKeyedThenUnkeyedThenRestored_SucceedsAndChainVerifies()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await KeyedSink(schema).RecordAsync(Event("corr-1", "auth.success"));
            await KeyedSink(schema).RecordAsync(Event("corr-2", "auth.success"));

            var anchorHash = (await ReadChainAsync(schema))[^1].EntryHash!;
            var t3 = new DateTimeOffset(2026, 7, 6, 0, 1, 0, TimeSpan.Zero);
            var h3 = AuditEntryHasher.ComputeEntryHash(
                anchorHash, t3, AuditEventType.Authentication, "user-1", AuditActorType.UserId, "http",
                "/api/v1/admin/x", "auth.success", AuditOutcome.Success, "corr-3", "10.0.0.1", "agent/1.0", "{}");
            await ExecuteAsync(schema, $$"""
                INSERT INTO "{{schema}}".audit_log (
                    timestamp, event_type, actor, actor_type, resource_type, resource_id,
                    action, outcome, correlation_id, remote_ip, user_agent, details, prev_hash, entry_hash)
                VALUES (
                    '2026-07-06T00:01:00Z', 'Authentication', 'user-1', 'UserId', 'http', '/api/v1/admin/x',
                    'auth.success', 'Success', 'corr-3', '10.0.0.1', 'agent/1.0', '{}', '{{anchorHash}}', '{{h3}}');
                """);
            await KeyedSink(schema).RecordAsync(Event("corr-4", "auth.success"));

            var before = await KeyedVerifier(schema).VerifyAsync();
            before.Verified.Should().BeFalse();
            before.FirstBrokenAuditId.Should().Be(3);

            var outcome = await Attestor(schema, ChainKey).AttestAsync(GapRequest(3));
            outcome.Status.Should().Be(AuditChainGapAttestationStatus.Attested, outcome.Detail);
            outcome.Attestation!.GapLastEntryHash.Should().Be(h3);
            outcome.Report!.Verified.Should().BeTrue(outcome.Report.FailureReason);
            outcome.Report.AttestedGapRows.Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_WithPreviousKeyAfterRotation_VerifiesPreAndPostRotationRows()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var rotatedKey = Enumerable.Repeat((byte)0x5A, 32).ToArray();
            await KeyedSink(schema).RecordAsync(Event("corr-old", "auth.success"));
            var rotatedSink = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema, rotatedKey);
            await rotatedSink.RecordAsync(Event("corr-new", "auth.success"));

            var withoutPrevious = new PostgresAuditLogIntegrityVerifier(Provider(schema), schema, rotatedKey);
            (await withoutPrevious.VerifyAsync()).Verified.Should().BeFalse();

            var withPrevious = new PostgresAuditLogIntegrityVerifier(
                Provider(schema), schema, new AuditChainKeySet(rotatedKey, ChainKey));
            var report = await withPrevious.VerifyAsync();
            report.Verified.Should().BeTrue(report.FailureReason);
            report.RowsChecked.Should().Be(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_HashedRows_WithoutChainKey_DoesNotVerify()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema);
            await sink.RecordAsync(Event("corr-auth", "auth.failure"));
            await sink.RecordAsync(Event("corr-token", "auth.token.issue"));

            var report = await Verifier(schema).VerifyAsync();
            report.Verified.Should().BeFalse("a hashed chain with no key configured does not verify");
            report.FailureReason.Should().Contain("key");
            report.RowsChecked.Should().Be(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_DetectsTampering_WhenRowDeletedBypassingRules()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);
            await sink.RecordAsync(Event("corr-a", "auth.success"));
            await sink.RecordAsync(Event("corr-b", "auth.success"));
            await sink.RecordAsync(Event("corr-c", "auth.success"));

            // Delete the middle row, bypassing the append-only rule.
            await ExecuteAsync(schema, $"""
                DROP RULE audit_log_no_delete ON "{schema}".audit_log;
                DELETE FROM "{schema}".audit_log
                    WHERE audit_id = (SELECT audit_id FROM "{schema}".audit_log ORDER BY audit_id OFFSET 1 LIMIT 1);
                CREATE RULE audit_log_no_delete AS ON DELETE TO "{schema}".audit_log DO INSTEAD NOTHING;
                """);

            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeFalse("a deleted row breaks the prev_hash chain link");
            report.FailureReason.Should().Contain("prev_hash");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Export_ReturnsTrail_OldestFirst_WithTimeRangeFilter()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema);

            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await sink.RecordAsync(Event("c0", "a0") with { Timestamp = t0 });
            await sink.RecordAsync(Event("c1", "a1") with { Timestamp = t0.AddHours(1) });
            await sink.RecordAsync(Event("c2", "a2") with { Timestamp = t0.AddHours(2) });

            var exporter = new PostgresAuditLogExporter(Provider(schema), schema);

            var all = await CollectAsync(exporter.ExportAsync(new AuditExportFilter()));
            all.Select(r => r.CorrelationId).Should().ContainInOrder("c0", "c1", "c2");

            // Time-range filter: [t0+1h, t0+2h) returns only the middle row.
            var windowed = await CollectAsync(exporter.ExportAsync(new AuditExportFilter
            {
                From = t0.AddHours(1),
                To = t0.AddHours(2),
            }));
            windowed.Should().ContainSingle().Which.CorrelationId.Should().Be("c1");

            // Action filter narrows to one row.
            var byAction = await CollectAsync(exporter.ExportAsync(new AuditExportFilter { Action = "a2" }));
            byAction.Should().ContainSingle().Which.CorrelationId.Should().Be("c2");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task Export_SetsTruncatedStatus_OnlyWhenAdditionalRowsExist()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema);
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await sink.RecordAsync(Event("c0", "a0") with { Timestamp = t0 });
            await sink.RecordAsync(Event("c1", "a1") with { Timestamp = t0.AddHours(1) });
            await sink.RecordAsync(Event("c2", "a2") with { Timestamp = t0.AddHours(2) });

            var exporter = new PostgresAuditLogExporter(Provider(schema), schema);
            (await exporter.CheckTruncatedAsync(new AuditExportFilter { Limit = 2 })).Should().BeTrue();
            (await exporter.CheckTruncatedAsync(new AuditExportFilter { Limit = 3 })).Should().BeFalse();

            var truncatedStatus = new AuditExportStatus();
            var limited = await CollectAsync(exporter.ExportAsync(new AuditExportFilter { Limit = 2 }, truncatedStatus));
            limited.Select(r => r.CorrelationId).Should().ContainInOrder("c0", "c1");
            truncatedStatus.Truncated.Should().BeTrue();

            var completeStatus = new AuditExportStatus();
            var complete = await CollectAsync(exporter.ExportAsync(new AuditExportFilter { Limit = 3 }, completeStatus));
            complete.Should().HaveCount(3);
            completeStatus.Truncated.Should().BeFalse();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static AuditEvent Event(string correlationId, string action) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        EventType = AuditEventType.Authentication,
        Actor = "user-1",
        ActorType = AuditActorType.UserId,
        ResourceType = "http",
        ResourceId = "/api/v1/admin/x",
        Action = action,
        Outcome = AuditOutcome.Success,
        CorrelationId = correlationId,
        RemoteIp = "10.0.0.1",
        UserAgent = "agent/1.0",
        Details = "{}",
    };

    private static readonly byte[] ChainKey = Enumerable.Repeat((byte)0x21, 32).ToArray();

    private TestConnectionProvider Provider(string schema) => new(fixture.DataSource, schema);

    private PostgresAuditLog KeyedSink(string schema)
        => new(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema, ChainKey);

    private PostgresAuditLogIntegrityVerifier Verifier(string schema) => new(Provider(schema), schema);

    private PostgresAuditLogIntegrityVerifier KeyedVerifier(string schema)
        => new(Provider(schema), schema, ChainKey);

    private static async Task<List<AuditEventRecord>> CollectAsync(IAsyncEnumerable<AuditEventRecord> source)
    {
        var results = new List<AuditEventRecord>();
        await foreach (var record in source)
        {
            results.Add(record);
        }

        return results;
    }

    private async Task EnsureAuditLogTableAsync(string schema)
    {
        await fixture.ExecuteAsync($"""
            CREATE TABLE IF NOT EXISTS "{schema}".audit_log (
                {AuditLogTestTable.Columns}
                entry_hash       CHAR(64)
            );

            DROP RULE IF EXISTS audit_log_no_update ON "{schema}".audit_log;
            CREATE RULE audit_log_no_update AS ON UPDATE TO "{schema}".audit_log DO INSTEAD NOTHING;

            DROP RULE IF EXISTS audit_log_no_delete ON "{schema}".audit_log;
            CREATE RULE audit_log_no_delete AS ON DELETE TO "{schema}".audit_log DO INSTEAD NOTHING;
            """);
    }

    private async Task ExecuteAsync(string schema, string sql)
    {
        await using var conn = await fixture.GetConnectionAsync(schema);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<List<ChainRow>> ReadChainAsync(string schema)
    {
        await using var conn = await fixture.GetConnectionAsync(schema);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT prev_hash, entry_hash FROM "{schema}".audit_log ORDER BY audit_id ASC;
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        var results = new List<ChainRow>();
        while (await reader.ReadAsync())
        {
            results.Add(new ChainRow(
                PrevHash: reader.IsDBNull(0) ? null : reader.GetString(0).TrimEnd(),
                EntryHash: reader.IsDBNull(1) ? null : reader.GetString(1).TrimEnd()));
        }

        return results;
    }

    private sealed record ChainRow(string? PrevHash, string? EntryHash);

    private sealed class TestConnectionProvider(NpgsqlDataSource dataSource, string schemaName) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET search_path TO \"{schemaName}\", public;";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return conn;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var conn = await OpenConnectionAsync(cancellationToken);
            try
            {
                var tx = await conn.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (conn, tx);
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}

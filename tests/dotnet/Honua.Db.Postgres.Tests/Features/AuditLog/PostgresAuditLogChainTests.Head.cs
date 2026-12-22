// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.AuditLog;

public sealed partial class PostgresAuditLogChainTests
{
    [IntegrationTest]
    public async Task RecordAsync_NumbersRowsContiguously_AndReportsTheHead()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);
            await sink.RecordAsync(Event("corr-a", "auth.success"));
            await sink.RecordBatchAsync([Event("corr-b", "auth.success"), Event("corr-c", "auth.success")]);

            (await ReadSequencesAsync(schema)).Should().Equal(1L, 2L, 3L);
            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeTrue();
            report.Head!.Sequence.Should().Be(3);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task RecordAsync_ConcurrentWriters_NumberRowsWithoutGapsOrRepeats()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var writers = Enumerable.Range(0, 16).Select(writer => writer % 4 == 0
                ? KeyedSink(schema).RecordBatchAsync(BatchOf(writer, 5))
                : KeyedSink(schema).RecordAsync(Event($"writer-{writer}", "auth.success")));

            await Task.WhenAll(writers);

            var expected = 4 * 5 + 12;
            (await ReadSequencesAsync(schema)).Should().Equal(Enumerable.Range(1, expected).Select(static i => (long)i));
            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeTrue();
            report.Head!.Sequence.Should().Be(expected);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task RecordAsync_AfterRolledBackTransaction_LeavesNoGap()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var provider = Provider(schema);
            var sink = new PostgresAuditLog(provider, NullLogger<PostgresAuditLog>.Instance, schema, ChainKey);
            await sink.RecordAsync(Event("kept-1", "auth.success"));

            await PostgresMutationTransaction.ExecuteAsync(
                provider,
                async () => await sink.RecordAsync(Event("rolled-back", "auth.success")),
                static _ => false,
                CancellationToken.None);
            await sink.RecordAsync(Event("kept-2", "auth.success"));

            (await ReadSequencesAsync(schema)).Should().Equal(1L, 2L);
            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeTrue();
            report.Head!.Sequence.Should().Be(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_DetectsTailRemoval_AgainstThePublishedHead()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);
            for (var i = 0; i < 3; i++)
            {
                await sink.RecordAsync(Event($"corr-{i}", "auth.success"));
            }

            var anchors = new InMemoryAnchorStore();
            var verifier = AnchoredVerifier(schema, anchors);
            await PublishHeadAsync(verifier, anchors);

            await DeleteBypassingRulesAsync(schema, $"""audit_id = (SELECT MAX(audit_id) FROM "{schema}".audit_log)""");

            var truncated = await verifier.VerifyAsync();
            truncated.Verified.Should().BeFalse("the stored head is ahead of the table");
            truncated.FailureReason.Should().Contain("removed from the end");

            await sink.RecordAsync(Event("corr-relinked", "auth.success"));
            var relinked = await verifier.VerifyAsync();
            relinked.Verified.Should().BeFalse("a new row at the published position is not the published row");
            relinked.FailureReason.Should().Contain("rewritten");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_UnnumberedWriterInterleavedWithNumberedWriter_VerifiesAndDetectsARemovedRow()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var numberedWriter = KeyedSink(schema);
            await numberedWriter.RecordAsync(Event("numbered-1", "auth.success"));
            await AppendKeyedUnnumberedRowAsync(schema, "unnumbered-1");
            await numberedWriter.RecordAsync(Event("numbered-2", "auth.success"));
            await AppendKeyedUnnumberedRowAsync(schema, "unnumbered-2");

            var anchors = new InMemoryAnchorStore();
            var verifier = AnchoredVerifier(schema, anchors);
            await PublishHeadAsync(verifier, anchors);

            await numberedWriter.RecordAsync(Event("numbered-3", "auth.success"));
            var mixed = await verifier.VerifyAsync();
            mixed.Verified.Should().BeTrue(mixed.FailureReason);
            mixed.Head!.Sequence.Should().Be(3);

            await DeleteBypassingRulesAsync(schema, "correlation_id = 'unnumbered-2'");
            (await verifier.VerifyAsync()).Verified.Should().BeFalse("a row between two others was removed");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_DetectsRemovedUnnumberedTail_AgainstThePublishedHead()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await KeyedSink(schema).RecordAsync(Event("numbered-1", "auth.success"));
            await AppendKeyedUnnumberedRowAsync(schema, "unnumbered-1");
            var anchors = new InMemoryAnchorStore();
            var verifier = AnchoredVerifier(schema, anchors);
            await PublishHeadAsync(verifier, anchors);

            await DeleteBypassingRulesAsync(schema, "correlation_id = 'unnumbered-1'");
            (await verifier.VerifyAsync()).FailureReason.Should().Contain("removed from the end");

            await KeyedSink(schema).RecordAsync(Event("numbered-2", "auth.success"));
            (await verifier.VerifyAsync()).FailureReason.Should().Contain("rewritten");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task AppendKeyedUnnumberedRowAsync(string schema, string correlationId)
    {
        var previous = (await ReadChainAsync(schema))[^1].EntryHash;
        await InsertUnnumberedRowAsync(
            schema,
            new UnnumberedRow(correlationId, new DateTimeOffset(2026, 7, 6, 0, 0, 0, TimeSpan.Zero), previous) { Key = ChainKey });
    }

    [IntegrationTest]
    public async Task Verify_DetectsEmptiedLog_AgainstThePublishedHead()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await KeyedSink(schema).RecordAsync(Event("corr-a", "auth.success"));
            var anchors = new InMemoryAnchorStore();
            var verifier = AnchoredVerifier(schema, anchors);
            await PublishHeadAsync(verifier, anchors);

            await DeleteBypassingRulesAsync(schema, "TRUE");

            var report = await verifier.VerifyAsync();
            report.Verified.Should().BeFalse();
            report.FailureReason.Should().Contain("removed from the end");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_DetectsHeadRemoval_WithoutRetentionRecord()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);
            for (var i = 0; i < 3; i++)
            {
                await sink.RecordAsync(Event($"corr-{i}", "auth.success"));
            }

            await DeleteBypassingRulesAsync(schema, $"""audit_id = (SELECT MIN(audit_id) FROM "{schema}".audit_log)""");

            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeFalse();
            report.FailureReason.Should().Contain("removed from the start");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Verify_RefusesPublishedHeadSignedWithAnotherKey()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            await KeyedSink(schema).RecordAsync(Event("corr-a", "auth.success"));
            var anchors = new InMemoryAnchorStore();
            var otherKey = Enumerable.Repeat((byte)0x42, 32).ToArray();
            await anchors.WriteAsync(AuditChainAnchor.Sign(otherKey, new AuditChainHead(1, 1, new string('0', 64)), DateTimeOffset.UtcNow));

            var report = await AnchoredVerifier(schema, anchors).VerifyAsync();

            report.Verified.Should().BeFalse();
            report.FailureReason.Should().Contain("not an anchor signed");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private PostgresAuditLogIntegrityVerifier AnchoredVerifier(string schema, IAuditChainAnchorStore anchors)
        => new(Provider(schema), schema, ChainKey) { AnchorStore = anchors };

    private static async Task PublishHeadAsync(PostgresAuditLogIntegrityVerifier verifier, InMemoryAnchorStore anchors)
    {
        var report = await verifier.VerifyAsync();
        report.Verified.Should().BeTrue();
        await anchors.WriteAsync(AuditChainAnchor.Sign(ChainKey, report.Head!, DateTimeOffset.UtcNow));
    }

    private Task DeleteBypassingRulesAsync(string schema, string predicate)
        => ExecuteAsync(schema, $"""
            DROP RULE audit_log_no_delete ON "{schema}".audit_log;
            DELETE FROM "{schema}".audit_log WHERE {predicate};
            CREATE RULE audit_log_no_delete AS ON DELETE TO "{schema}".audit_log DO INSTEAD NOTHING;
            """);

    private async Task<List<long>> ReadSequencesAsync(string schema)
    {
        await using var conn = await fixture.GetConnectionAsync(schema);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""SELECT chain_seq FROM "{schema}".audit_log ORDER BY audit_id ASC;""";
        await using var reader = await cmd.ExecuteReaderAsync();
        var results = new List<long>();
        while (await reader.ReadAsync())
        {
            results.Add(reader.GetInt64(0));
        }

        return results;
    }

    private sealed class InMemoryAnchorStore : IAuditChainAnchorStore
    {
        private AuditChainAnchor? _anchor;

        public Task<AuditChainAnchor?> ReadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_anchor);

        public Task<bool> WriteAsync(AuditChainAnchor anchor, CancellationToken cancellationToken = default)
        {
            _anchor = anchor;
            return Task.FromResult(true);
        }
    }
}

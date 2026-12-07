// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.AuditLog;

[Collection("Database")]
public sealed class PostgresAuditLogReaderTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task ListAsync_ReturnsNewestFirst()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogReaderTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(new TestConnectionProvider(fixture.DataSource, schema),
                NullLogger<PostgresAuditLog>.Instance, schemaName: schema);

            await sink.RecordAsync(BuildEvent(new DateTimeOffset(2026, 5, 20, 8, 0, 0, TimeSpan.Zero), "first"));
            await sink.RecordAsync(BuildEvent(new DateTimeOffset(2026, 5, 20, 9, 0, 0, TimeSpan.Zero), "second"));

            var reader = new PostgresAuditLogReader(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var page = await reader.ListAsync(new AuditLogFilter { PageSize = 10 });

            page.Items.Should().HaveCount(2);
            page.Items[0].CorrelationId.Should().Be("second");
            page.Items[1].CorrelationId.Should().Be("first");
            page.NextCursor.Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ListAsync_PaginatesViaCursor()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogReaderTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(new TestConnectionProvider(fixture.DataSource, schema),
                NullLogger<PostgresAuditLog>.Instance, schemaName: schema);

            for (var i = 0; i < 5; i++)
            {
                await sink.RecordAsync(BuildEvent(new DateTimeOffset(2026, 5, 20, 8, 0, i, TimeSpan.Zero), $"corr-{i}"));
            }

            var reader = new PostgresAuditLogReader(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var first = await reader.ListAsync(new AuditLogFilter { PageSize = 2 });
            first.Items.Should().HaveCount(2);
            first.NextCursor.Should().NotBeNullOrEmpty();

            var second = await reader.ListAsync(new AuditLogFilter { PageSize = 2, Cursor = first.NextCursor });
            second.Items.Should().HaveCount(2);
            var firstIds = first.Items.Select(item => item.AuditId).ToArray();
            second.Items.Select(item => item.AuditId).Should().NotIntersectWith(firstIds);

            var third = await reader.ListAsync(new AuditLogFilter { PageSize = 2, Cursor = second.NextCursor });
            third.Items.Should().HaveCount(1);
            third.NextCursor.Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ListAsync_WithValidCursorOutsideResultRange_ReturnsEmptyPage()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogReaderTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(new TestConnectionProvider(fixture.DataSource, schema),
                NullLogger<PostgresAuditLog>.Instance, schemaName: schema);
            await sink.RecordAsync(BuildEvent(new DateTimeOffset(2026, 5, 20, 8, 0, 0, TimeSpan.Zero), "corr"));

            var reader = new PostgresAuditLogReader(new TestConnectionProvider(fixture.DataSource, schema), schema);

            var page = await reader.ListAsync(new AuditLogFilter
            {
                PageSize = 10,
                Cursor = AuditLogCursor.Encode(
                    new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    auditId: 1),
            });

            page.Items.Should().BeEmpty();
            page.NextCursor.Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Theory]
    [MemberData(nameof(MalformedCursors))]
    public async Task ListAsync_WithMalformedCursor_ThrowsTypedException(string cursor)
    {
        var reader = new PostgresAuditLogReader(
            new TestConnectionProvider(fixture.DataSource, "unused_for_invalid_cursor"),
            schemaName: "unused_for_invalid_cursor");

        var act = () => reader.ListAsync(new AuditLogFilter { Cursor = cursor });

        await act.Should().ThrowAsync<InvalidAuditLogCursorException>()
            .WithMessage("*cursor*malformed*");
    }

    public static TheoryData<string> MalformedCursors => new()
    {
        "not-base64",
        Base64Url.Encode("9223372036854775807:1"),
        Base64Url.Encode("0:not-a-number"),
        Base64Url.Encode("0:0"),
        Base64Url.Encode("0:-1"),
        Base64Url.Encode("0:+1"),
    };

    [IntegrationTest]
    public async Task ListAsync_FiltersByActorAndAction()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogReaderTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(new TestConnectionProvider(fixture.DataSource, schema),
                NullLogger<PostgresAuditLog>.Instance, schemaName: schema);

            await sink.RecordAsync(BuildEvent(DateTimeOffset.UtcNow, "corr-a", actor: "alice", action: "alert.acknowledge"));
            await sink.RecordAsync(BuildEvent(DateTimeOffset.UtcNow, "corr-b", actor: "bob", action: "alert.resolve"));
            await sink.RecordAsync(BuildEvent(DateTimeOffset.UtcNow, "corr-c", actor: "alice", action: "alert.resolve"));

            var reader = new PostgresAuditLogReader(new TestConnectionProvider(fixture.DataSource, schema), schema);

            var byActor = await reader.ListAsync(new AuditLogFilter { Actor = "alice", PageSize = 10 });
            byActor.Items.Should().HaveCount(2);
            byActor.Items.Should().OnlyContain(item => item.Actor == "alice");

            var byAction = await reader.ListAsync(new AuditLogFilter { Action = "alert.resolve", PageSize = 10 });
            byAction.Items.Should().HaveCount(2);
            byAction.Items.Should().OnlyContain(item => item.Action == "alert.resolve");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ListAndExportAsync_HasAgentFilter_SeparatesAgentAndNonAgentRowsAcrossPages()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogReaderTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var connectionProvider = new TestConnectionProvider(fixture.DataSource, schema);
            await SeedAgentAndHumanAuditRowsAsync(connectionProvider, schema, humanCount: 30);

            var reader = new PostgresAuditLogReader(connectionProvider, schema);
            var agentsPage = await reader.ListAsync(new AuditLogFilter { HasAgent = true, PageSize = 25 });
            agentsPage.Items.Should().ContainSingle();
            agentsPage.Items[0].CorrelationId.Should().Be("corr-agent");
            agentsPage.Items[0].ActorAgent.Should().Be("claude-code");
            agentsPage.NextCursor.Should().BeNull();

            var peoplePage1 = await reader.ListAsync(new AuditLogFilter
            {
                ActorTypes = [AuditActorType.UserId],
                HasAgent = false,
                PageSize = 25
            });
            peoplePage1.Items.Should().HaveCount(25).And.OnlyContain(item => item.ActorAgent is null);
            peoplePage1.NextCursor.Should().NotBeNull();

            var peoplePage2 = await reader.ListAsync(new AuditLogFilter
            {
                ActorTypes = [AuditActorType.UserId],
                HasAgent = false,
                PageSize = 25,
                Cursor = peoplePage1.NextCursor
            });
            peoplePage2.Items.Should().HaveCount(5).And.OnlyContain(item => item.ActorAgent is null);

            await AssertHasAgentExportsAsync(new PostgresAuditLogExporter(connectionProvider, schema));
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static async Task SeedAgentAndHumanAuditRowsAsync(
        TestConnectionProvider connectionProvider,
        string schema,
        int humanCount)
    {
        var sink = new PostgresAuditLog(connectionProvider, NullLogger<PostgresAuditLog>.Instance, schemaName: schema);
        var baseTime = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

        await sink.RecordAsync(BuildEvent(baseTime, "corr-agent", actor: "alice", action: "layer.publish") with
        {
            ActorAgent = "claude-code"
        });
        for (var index = 1; index <= humanCount; index++)
        {
            await sink.RecordAsync(BuildEvent(baseTime.AddSeconds(index), $"corr-human-{index}", actor: "alice", action: "layer.publish"));
        }
    }

    private static async Task AssertHasAgentExportsAsync(PostgresAuditLogExporter exporter)
    {
        var exportedAgents = new List<AuditEventRecord>();
        await foreach (var record in exporter.ExportAsync(new AuditExportFilter { HasAgent = true }))
        {
            exportedAgents.Add(record);
        }

        exportedAgents.Should().ContainSingle().Which.CorrelationId.Should().Be("corr-agent");

        var exportedHumans = new List<AuditEventRecord>();
        await foreach (var record in exporter.ExportAsync(new AuditExportFilter { HasAgent = false }))
        {
            exportedHumans.Add(record);
        }

        exportedHumans.Should().HaveCount(30).And.OnlyContain(item => item.ActorAgent is null);
    }

    private static AuditEvent BuildEvent(DateTimeOffset timestamp, string correlation,
        string actor = "operator", string action = "test.action")
    {
        return new AuditEvent
        {
            Timestamp = timestamp,
            EventType = AuditEventType.AdminAction,
            Actor = actor,
            ActorType = AuditActorType.UserId,
            ResourceType = "alert_event",
            ResourceId = "1",
            Action = action,
            Outcome = AuditOutcome.Success,
            CorrelationId = correlation
        };
    }

    private async Task EnsureAuditLogTableAsync(string schema)
    {
        await fixture.ExecuteAsync($"""
            CREATE TABLE IF NOT EXISTS "{schema}".audit_log (
                {AuditLogTestTable.Columns}
                entry_hash       CHAR(64),
                CONSTRAINT chk_audit_log_event_type_{schema} CHECK (event_type IN (
                    'Authentication','Authorization','AdminAction',
                    'ConfigChange','DataExport','DataDelete')),
                CONSTRAINT chk_audit_log_actor_type_{schema} CHECK (actor_type IN (
                    'Anonymous','UserId','ApiKey','System')),
                CONSTRAINT chk_audit_log_outcome_{schema} CHECK (outcome IN (
                    'Success','Failure','Denied'))
            );

            CREATE INDEX IF NOT EXISTS idx_audit_log_timestamp_id_{schema}
                ON "{schema}".audit_log (timestamp DESC, audit_id DESC);
            """);
    }

    private sealed class TestConnectionProvider(NpgsqlDataSource dataSource, string schema) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET search_path TO \"{schema}\", public;";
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

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Observability;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Db.Postgres.Tests.Features.Observability;

[Collection("Database")]
public sealed class PostgresOpsExternalEventStoreTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task AppendAsync_ConcurrentRedeliveryAndRestart_PreservesOneOriginalEvent()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresOpsExternalEventStoreTests));
        try
        {
            await ApplyMigrationAsync(schema);
            var provider = new TestDatabaseConnectionProvider(fixture.DataSource, () => schema);
            var now = DateTimeOffset.UtcNow;
            var original = new OpsExternalEvent("event-1", now, """{"source":"test","original":true}""");
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                new PostgresOpsExternalEventStore(provider, schema).AppendAsync(original)));
            var restarted = new PostgresOpsExternalEventStore(provider, schema);
            var replayed = await restarted.AppendAsync(original with { Body = """{"source":"test","replacement":true}""", OccurredAt = now.AddHours(1) });
            replayed.Id.Should().Be(original.Id);
            replayed.OccurredAt.Should().BeCloseTo(original.OccurredAt, TimeSpan.FromMilliseconds(1));
            replayed.Body.Should().Contain("original").And.NotContain("replacement");
            var events = await restarted.ReadRecentAsync(TestEventsSince(now.AddMinutes(-1)));
            events.Should().ContainSingle();
            events[0].Id.Should().Be(original.Id);
            events[0].Body.Should().Contain("original").And.NotContain("replacement");
            (await restarted.ReadRecentAsync(TestEventsSince(now.AddMinutes(1)))).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task AppendAsync_ExpiredReceipt_PrunesAfterDurableWrite()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresOpsExternalEventStoreTests));
        try
        {
            await ApplyMigrationAsync(schema);
            var store = new PostgresOpsExternalEventStore(new TestDatabaseConnectionProvider(fixture.DataSource, () => schema), schema);
            var now = DateTimeOffset.UtcNow;
            await store.AppendAsync(new OpsExternalEvent("expired", now, """{"source":"test"}"""));
            await using (var connection = await fixture.DataSource.OpenConnectionAsync())
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = $"UPDATE \"{schema}\".ops_external_events SET received_at = now() - interval '31 days'";
                await command.ExecuteNonQueryAsync();
            }

            await store.AppendAsync(new OpsExternalEvent("current", now, """{"source":"test"}"""));
            (await store.ReadRecentAsync(TestEventsSince(now.AddMinutes(-1)))).Should().ContainSingle().Which.Id.Should().Be("current");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ReadRecentAsync_PagesThroughTheRequestedKinds_InOrderWithoutGapsOrRepeats()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresOpsExternalEventStoreTests));
        try
        {
            await ApplyMigrationAsync(schema);
            var store = new PostgresOpsExternalEventStore(new TestDatabaseConnectionProvider(fixture.DataSource, () => schema), schema);
            var now = DateTimeOffset.UtcNow;
            await AppendMixedKindsAsync(store, now);

            var query = new OpsExternalEventQuery
            {
                Since = now.AddHours(-1),
                Kinds = [new("one-type", "wanted"), new("any-type")],
                PageSize = 2,
            };
            var first = await store.ReadRecentAsync(query);
            var second = await store.ReadRecentAsync(query with { After = first[^1] });
            var third = await store.ReadRecentAsync(query with { After = second[^1] });
            var fourth = await store.ReadRecentAsync(query with { After = third[^1] });

            first.Select(e => e.Id).Should().Equal("f-newest", "a-same-time");
            second.Select(e => e.Id).Should().Equal("b-same-time", "c-same-time");
            third.Select(e => e.Id).Should().Equal("d-same-time", "a-oldest");
            fourth.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ListStoredAsync_PagesThroughEveryKind_NewestFirstWithoutGapsOrRepeats()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresOpsExternalEventStoreTests));
        try
        {
            await ApplyMigrationAsync(schema);
            var store = new PostgresOpsExternalEventStore(new TestDatabaseConnectionProvider(fixture.DataSource, () => schema), schema);
            var now = DateTimeOffset.UtcNow;
            await AppendMixedKindsAsync(store, now);

            var listed = new List<string>();
            TimeOrderedCursor? after = null;
            do
            {
                var page = await store.ListStoredAsync(new OpsStoredEventQuery { After = after, PageSize = 3 });
                page.Events.Should().HaveCountLessThanOrEqualTo(3).And.OnlyContain(e => e.ReceivedAt >= now.AddMinutes(-1));
                listed.AddRange(page.Events.Select(e => e.Event.Id));
                after = page.Next is null ? null : TimeOrderedCursor.Decode(page.Next.Encode());
            }
            while (after is not null);

            listed.Should().Equal(
                "f-newest", "x-other-type", "y-other-source", "a-same-time", "b-same-time", "c-same-time", "d-same-time", "a-oldest");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ListStoredAsync_KeepsOnlyTheRequestedTimeWindowAndKind()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresOpsExternalEventStoreTests));
        try
        {
            await ApplyMigrationAsync(schema);
            var store = new PostgresOpsExternalEventStore(new TestDatabaseConnectionProvider(fixture.DataSource, () => schema), schema);
            var now = DateTimeOffset.UtcNow;
            await AppendMixedKindsAsync(store, now);

            var page = await store.ListStoredAsync(new OpsStoredEventQuery
            {
                From = now.AddMinutes(-2.5),
                To = now.AddMinutes(-0.5),
                Kind = "wanted",
                PageSize = 50,
            });

            page.Next.Should().BeNull();
            page.Events.Select(e => e.Event.Id).Should().Equal("y-other-source", "a-same-time", "b-same-time", "d-same-time");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static async Task AppendMixedKindsAsync(PostgresOpsExternalEventStore store, DateTimeOffset now)
    {
        foreach (var (id, age, body) in new[]
        {
            ("a-oldest", 3, """{"source":"any-type","detail-type":"whatever"}"""),
            ("a-same-time", 2, """{"source":"one-type","detail-type":"wanted"}"""),
            ("b-same-time", 2, """{"source":"one-type","detail-type":"wanted"}"""),
            ("c-same-time", 2, """{"source":"any-type","detail-type":"whatever"}"""),
            ("d-same-time", 2, """{"source":"one-type","detail-type":"wanted"}"""),
            ("x-other-type", 1, """{"source":"one-type","detail-type":"unwanted"}"""),
            ("y-other-source", 1, """{"source":"unlisted","detail-type":"wanted"}"""),
            ("f-newest", 0, """{"source":"one-type","detail-type":"wanted"}"""),
        })
        {
            await store.AppendAsync(new OpsExternalEvent(id, now.AddMinutes(-age), body));
        }
    }

    private static OpsExternalEventQuery TestEventsSince(DateTimeOffset since)
        => new() { Since = since, Kinds = [new OpsExternalEventKind("test")] };

    private async Task ApplyMigrationAsync(string schema)
    {
        var sql = await File.ReadAllTextAsync(Path.Join(AppContext.BaseDirectory, "Migrations", "161_CreateOpsExternalEvents.sql"));
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql.Replace("$HonuaSchema$", $"\"{schema}\"", StringComparison.Ordinal);
        await command.ExecuteNonQueryAsync();
    }
}

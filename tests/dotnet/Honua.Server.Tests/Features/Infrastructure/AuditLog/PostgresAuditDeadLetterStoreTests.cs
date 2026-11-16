// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Server.Features.Infrastructure.AuditLog.Export;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.AuditLog;

[Collection("Database")]
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresAuditDeadLetterStoreTests(DatabaseFixtureAdapter database) : IAsyncLifetime
{
    private readonly string _schema = "audit_dead_letters_" + Guid.NewGuid().ToString("N");

    public async Task InitializeAsync()
    {
        await database.CreateSchemaUnderLockAsync(_schema);
        await using var stream = typeof(PostgresAuditDeadLetterStore).Assembly.GetManifestResourceStream(
            "Honua.Server.Migrations.190_CreateAuditDeadLetters.sql")
            ?? throw new InvalidOperationException("Audit dead-letter migration is missing.");
        using var reader = new StreamReader(stream);
        await database.ExecuteDdlUnderLockAsync((await reader.ReadToEndAsync())
            .Replace("$HonuaSchema$", _schema, StringComparison.Ordinal));
    }

    public Task DisposeAsync() => database.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task StoreAsync_ConnectionPoolRecreated_PreservesCompleteBatch()
    {
        var events = new[] { Event("first"), Event("second") };
        var before = DateTimeOffset.UtcNow;
        await using (var writerPool = NpgsqlDataSource.Create(database.ConnectionString))
        {
            var writer = new PostgresAuditDeadLetterStore(new JobStoreDatabase(writerPool, _schema));
            await writer.StoreAsync(events, "test-sink", "forward failed", CancellationToken.None);
        }

        await using var readerPool = NpgsqlDataSource.Create(database.ConnectionString);
        var reader = new PostgresAuditDeadLetterStore(new JobStoreDatabase(readerPool, _schema));
        var batches = await reader.ListAsync(CancellationToken.None);
        var batch = batches.Should().ContainSingle().Subject;
        batch.Events.Should().BeEquivalentTo(events, options => options.WithStrictOrdering());
        batch.SinkType.Should().Be("test-sink");
        batch.Error.Should().Be("forward failed");
        batch.FailedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow);
    }

    [IntegrationTest]
    public async Task StoreAsync_ConcurrentInstances_PreserveEveryBatch()
    {
        var first = new PostgresAuditDeadLetterStore(new JobStoreDatabase(database.DataSource, _schema));
        var second = new PostgresAuditDeadLetterStore(new JobStoreDatabase(database.DataSource, _schema));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
            (index % 2 == 0 ? first : second).StoreAsync([Event(index.ToString(CultureInfo.InvariantCulture))], "test", "failure", CancellationToken.None)));

        var batches = await second.ListAsync(CancellationToken.None);
        batches.Should().HaveCount(20);
        batches.SelectMany(batch => batch.Events).Select(item => item.CorrelationId)
            .Should().BeEquivalentTo(Enumerable.Range(0, 20).Select(index => index.ToString(CultureInfo.InvariantCulture)));
    }

    [IntegrationTest]
    public async Task StoreAsync_EmptyBatchAndMissingError_RoundTrip()
    {
        var store = new PostgresAuditDeadLetterStore(new JobStoreDatabase(database.DataSource, _schema));
        await store.StoreAsync([], string.Empty, null!, CancellationToken.None);
        var batch = (await store.ListAsync(CancellationToken.None)).Should().ContainSingle().Subject;
        batch.Events.Should().BeEmpty();
        batch.SinkType.Should().BeEmpty();
        batch.Error.Should().BeEmpty();
    }

    private static AuditEvent Event(string correlationId) => new()
    {
        Timestamp = DateTimeOffset.Parse("2026-11-14T01:02:03.1234567+02:00", CultureInfo.InvariantCulture),
        EventType = AuditEventType.AdminAction,
        Actor = "operator",
        ActorType = AuditActorType.UserId,
        ResourceType = "layer",
        ResourceId = "42",
        Action = "publish",
        Outcome = AuditOutcome.Failure,
        CorrelationId = correlationId,
        RemoteIp = "192.0.2.1",
        UserAgent = "test",
        Details = "sanitized details: \"sample\"",
    };
}

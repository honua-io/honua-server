// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Infrastructure.AuditLog;

public sealed class DroppedAuditEventLogTests : IDisposable
{
    private readonly LogEventCapture _logs = new();
    private readonly LoggerFactory _loggers;
    private readonly PostgresAuditLog _auditLog;

    public DroppedAuditEventLogTests()
    {
        _loggers = new LoggerFactory([_logs]);
        var unreachable = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        unreachable.OpenConnectionAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new NpgsqlException("unreachable"));
        _auditLog = new PostgresAuditLog(unreachable, _loggers.CreateLogger<PostgresAuditLog>());
    }

    [UnitTest]
    public async Task RecordAsync_WhenTheRowCannotBeWritten_LogsWhoDidWhat()
    {
        await _auditLog.RecordAsync(RoleChangeBy("operator-1"));

        var line = Assert.Single(_logs.Events);
        AssertNamesRoleChangeBy("operator-1", line);
        Assert.IsType<NpgsqlException>(line.Exception);
    }

    [UnitTest]
    public async Task RecordBatchAsync_WhenTheStoreCannotBeReached_LogsTheCauseOnceAndEveryEvent()
    {
        await _auditLog.RecordBatchAsync([RoleChangeBy("operator-1"), RoleChangeBy("operator-2")]);

        Assert.Single(_logs.Events, line => line.Exception is NpgsqlException);
        Assert.Collection(
            _logs.Events.Where(line => line.Exception is null),
            line => AssertNamesRoleChangeBy("operator-1", line),
            line => AssertNamesRoleChangeBy("operator-2", line));
    }

    public void Dispose()
    {
        _loggers.Dispose();
        _logs.Dispose();
    }

    private static void AssertNamesRoleChangeBy(string actor, CapturedLogEvent line)
    {
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Equal("admin.role.update", line.Properties["Action"]);
        Assert.Equal(actor, line.Properties.GetValueOrDefault("Actor"));
        Assert.Equal("/api/v1/admin/roles/7", line.Properties["ResourceId"]);
        Assert.Equal(AuditOutcome.Success, line.Properties["Outcome"]);
        Assert.Equal("correlation-1", line.Properties["CorrelationId"]);
        Assert.Equal(DateTimeOffset.UnixEpoch, line.Properties["OccurredAt"]);
    }

    private static AuditEvent RoleChangeBy(string actor) => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        EventType = AuditEventType.Authorization,
        Actor = actor,
        ActorType = AuditActorType.UserId,
        ResourceType = "role",
        ResourceId = "/api/v1/admin/roles/7",
        Action = "admin.role.update",
        Outcome = AuditOutcome.Success,
        CorrelationId = "correlation-1",
    };
}

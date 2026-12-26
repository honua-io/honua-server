// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Server.Features.Infrastructure.AuditLog.Export;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure.AuditLog.Export;

[Protocol(TestProtocols.TestQuality)]
public sealed class AuditExportBackgroundServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExportingAuditLog_WithConfiguredSink_DeliversRecordedAuditEvent()
    {
        var received = new TaskCompletionSource<IReadOnlyList<AuditEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new CapturingSink(events =>
        {
            received.TrySetResult(events);
            return Task.FromResult(AuditSinkResult.Success());
        });
        using var exporter = CreateExporter([sink]);
        await exporter.StartAsync(CancellationToken.None);

        var inner = new RecordingAuditLog("audit-1");
        var auditLog = new ExportingAuditLog(inner, exporter);
        var evt = CreateEvent("service.create");

        var auditId = await auditLog.RecordAsync(evt, CancellationToken.None);
        var delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await exporter.StopAsync(CancellationToken.None);

        auditId.Should().Be("audit-1");
        delivered.Should().ContainSingle().Which.Should().Be(evt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExportingAuditLog_WhenInnerRecordReturnsNull_DoesNotExport()
    {
        var sent = 0;
        var sink = new CapturingSink(_ =>
        {
            Interlocked.Increment(ref sent);
            return Task.FromResult(AuditSinkResult.Success());
        });
        using var exporter = CreateExporter([sink]);
        await exporter.StartAsync(CancellationToken.None);

        var auditLog = new ExportingAuditLog(new RecordingAuditLog(null), exporter);
        var auditId = await auditLog.RecordAsync(CreateEvent("service.create"), CancellationToken.None);
        await exporter.StopAsync(CancellationToken.None);

        auditId.Should().BeNull();
        sent.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Enqueue_WhenDestinationQueueIsFull_DropsWithoutBlockingAndReportsDegraded()
    {
        var sink = new CapturingSink(_ => Task.FromResult(AuditSinkResult.Success()));
        using var exporter = CreateExporter([sink]);

        for (var i = 0; i < AuditExportBackgroundService.QueuedEventCapacity + 3; i++)
        {
            exporter.Enqueue(CreateEvent($"event.{i}"));
        }

        exporter.DroppedCount.Should().Be(3);

        var health = await CheckHealthAsync(exporter);
        health.Status.Should().Be(HealthStatus.Degraded);
        health.Data["dropped_events"].Should().Be(3L);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ForwardAsync_WhenDestinationFails_DeadLettersAndReportsDegraded()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new CapturingSink(_ =>
        {
            done.TrySetResult();
            return Task.FromResult(AuditSinkResult.PermanentFailure("destination rejected"));
        });
        var deadLetters = new InMemoryAuditDeadLetterStore();
        using var exporter = CreateExporter([sink], deadLetters);
        await exporter.StartAsync(CancellationToken.None);

        exporter.Enqueue(CreateEvent("policy.update"));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await exporter.StopAsync(CancellationToken.None);

        exporter.DeadLetteredCount.Should().Be(1);
        (await deadLetters.ListAsync(CancellationToken.None)).Should().ContainSingle();

        var health = await CheckHealthAsync(exporter);
        health.Status.Should().Be(HealthStatus.Degraded);
        health.Data["dead_lettered_events"].Should().Be(1L);
    }

    private static AuditExportBackgroundService CreateExporter(
        IEnumerable<IAuditSink> sinks,
        InMemoryAuditDeadLetterStore? deadLetters = null)
    {
        var dispatcher = new AuditExportDispatcher(
            new AuditExportDispatcherOptions { MaxRetries = 0 },
            deadLetters ?? new InMemoryAuditDeadLetterStore(),
            NullLogger<AuditExportDispatcher>.Instance);
        return new AuditExportBackgroundService(
            sinks,
            dispatcher,
            NullLogger<AuditExportBackgroundService>.Instance);
    }

    private static async Task<HealthCheckResult> CheckHealthAsync(AuditExportBackgroundService exporter)
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(exporter)
            .BuildServiceProvider();
        var check = new AuditExportHealthCheck(provider);
        return await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);
    }

    private static AuditEvent CreateEvent(string action) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        EventType = AuditEventType.AdminAction,
        Actor = "admin-1",
        ActorType = AuditActorType.UserId,
        ResourceType = "service",
        ResourceId = "svc-1",
        Action = action,
        Outcome = AuditOutcome.Success,
        CorrelationId = Guid.NewGuid().ToString("D"),
    };

    private sealed class RecordingAuditLog(string? returnId) : IAuditLog
    {
        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => Task.FromResult(returnId);
    }

    private sealed class CapturingSink(Func<IReadOnlyList<AuditEvent>, Task<AuditSinkResult>> handler) : IAuditSink
    {
        public string SinkType => "test-sink";

        public string? Region => null;

        public Task<AuditSinkResult> SendAsync(IReadOnlyList<AuditEvent> events, CancellationToken ct)
            => handler(events);
    }
}

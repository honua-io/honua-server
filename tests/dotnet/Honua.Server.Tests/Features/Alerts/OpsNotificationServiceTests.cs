// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Alerts;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Honua.Server.Tests.Infrastructure.Telemetry;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class OpsNotificationServiceTests
{
    [UnitTheory]
    [InlineData(ExecutionJobKind.FileImport, 1)]
    [InlineData(ExecutionJobKind.Geoprocessing, 0)]
    public async Task JobTerminalCallback_SendsOnlyFailedUserImportsStraightAway(ExecutionJobKind kind, int expectedNotices)
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notificationService = Create(outbox, out _, enabled: true, channels: ["webhook"]);
        var options = Options.Create(new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions
            {
                Enabled = true,
                Channels = ["webhook"],
            },
        });
        var services = new ServiceCollection();
        services.AddSingleton(notificationService);
        await using var provider = services.BuildServiceProvider();
        var callback = new OpsJobTerminalCallback(
            provider.GetRequiredService<IServiceScopeFactory>(),
            options,
            NullLogger<OpsJobTerminalCallback>.Instance);

        await callback.OnTerminalAsync(FailedJob(kind), CancellationToken.None);

        await outbox.Received(expectedNotices).CommitEvaluationAsync(
            Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].AlertEvent.Severity == AlertSeverity.Warning &&
                entries[0].AlertEvent.OperationInstanceId == "opinst-exact" &&
                entries[0].AlertEvent.CorrelationId == "corr-exact" &&
                entries[0].AlertEvent.AuditId == "audit-exact"),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void FailedImportNotice_IsPlainLanguageAndLinksTheImportReport()
    {
        var notice = OpsJobTerminalCallback.FailedImportNotice(FailedJob(ExecutionJobKind.FileImport));

        notice.Severity.Should().Be(AlertSeverity.Warning);
        notice.Title.Should().Be("The import into parcels failed");
        notice.Body.Should().Contain("parcels.csv").And.NotContain("job-exact");
        notice.Title.Should().NotContain("job-exact");
        notice.JobId.Should().Be("job-exact", "an agent finds the failed job by it");
        notice.Attributes!["importReport"].Should().Be("/api/v1/admin/import/reports?table=parcels");
    }

    private static ExecutionJobRecord FailedJob(ExecutionJobKind kind)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = "job-exact",
            Status = ExecutionJobStatus.Failed,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = now,
            ErrorMessage = "Npgsql.PostgresException 23505 at job-exact",
            Audit = new OperationAuditInfo
            {
                OperationInstanceId = "opinst-exact",
                CorrelationId = "corr-exact",
                AuditId = "audit-exact",
            },
            Spec = new ExecutionJobSpec
            {
                Kind = kind,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test",
                WorkloadName = "file-import:parcels",
                Parameters = new Dictionary<string, string>
                {
                    ["import.table_name"] = "parcels",
                    ["import.file_name"] = "parcels.csv",
                },
            },
        };
    }

    [UnitTest]
    public async Task NotifyAsync_WhenEnabled_EnqueuesOpsEventToConfiguredChannel()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();

        var sut = Create(outbox, out _, enabled: true, channels: ["webhook"]);

        await sut.NotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None);

        // Ops event appended AND its dispatch enqueued atomically, with the ops source discriminator.
        await outbox.Received(1).CommitEvaluationAsync(
            Arg.Is<IReadOnlyCollection<AlertStateSnapshot>>(states => states.Count == 0),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].AlertEvent.Source == AlertEventSources.Ops &&
                entries[0].AlertEvent.RuleId == 0 &&
                entries[0].AlertEvent.DedupeKey == "ops:deploy-workflow:op-1:Failed" &&
                entries[0].AlertEvent.JobId == "job-exact" &&
                entries[0].AlertEvent.OperationInstanceId == "opinst-exact" &&
                entries[0].AlertEvent.CorrelationId == "corr-exact" &&
                entries[0].AlertEvent.AuditId == "audit-exact" &&
                entries[0].AlertEvent.ProposalId == "proposal-exact" &&
                entries[0].Channels.Contains(AlertChannelType.Webhook)),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task NotifyAsync_StampsTheEventWithTheInjectedClock()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var clock = new AdjustableAlertClock();
        var sut = Create(outbox, out _, enabled: true, channels: ["webhook"], time: clock);

        await sut.NotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None);

        await outbox.Received(1).CommitEvaluationAsync(
            Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 && entries[0].AlertEvent.OccurredAt == clock.Now),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task NotifyAsync_WhenDisabled_DoesNotEnqueue()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var sut = Create(outbox, out _, enabled: false, channels: ["webhook"]);

        await sut.NotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None);

        await outbox.DidNotReceive().AppendAndEnqueueAsync(
            Arg.Any<AlertEventEnvelope>(), Arg.Any<ImmutableArray<AlertChannelType>>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task NotifyAsync_BelowMinSeverity_DoesNotEnqueue()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var sut = Create(outbox, out _, enabled: true, channels: ["webhook"], minSeverity: AlertSeverity.Warning);

        await sut.NotifyAsync(Notification(AlertSeverity.Info), CancellationToken.None);

        await outbox.DidNotReceive().AppendAndEnqueueAsync(
            Arg.Any<AlertEventEnvelope>(), Arg.Any<ImmutableArray<AlertChannelType>>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task NotifyAsync_CommunityInstall_KeepsEnterpriseChannelsForOperatorNotices()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();

        // No alert-product license: ops notices are the deployment's own operator messages, so
        // the Enterprise alerting channels (SNS, email) must not be filtered out.
        var sut = Create(outbox, out _, enabled: true, channels: ["aws_sns", "email"]);

        await sut.NotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None);

        await outbox.Received(1).CommitEvaluationAsync(
            Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].Channels.SequenceEqual(new[] { AlertChannelType.AwsSns, AlertChannelType.Email })),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task NotifyAsync_WhenChannelCircuitOpen_QueuesTheOneTimeNoticeForRecovery()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();

        // Threshold 1 so a single dead-letter trips the breaker for the webhook channel.
        var channelState = new InMemoryAlertChannelDeliveryStateStore();
        var sut = Create(outbox, out var breaker, enabled: true, channels: ["webhook"], circuitThreshold: 1, channelState: channelState);
        await channelState.RecordDeadLetterAsync(breaker.DeadLetterTrip(AlertChannelType.Webhook)!);

        await sut.NotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None);

        // The dispatcher holds the queued row while the circuit is open, so the notice arrives after recovery.
        await outbox.Received(1).CommitEvaluationAsync(
            Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].AlertEvent.Source == AlertEventSources.Ops &&
                entries[0].Channels.SequenceEqual(new[] { AlertChannelType.Webhook })),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task TryNotify_WithoutDeliverableChannel_DoesNotConsumeOutboxIdentity()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var channelState = new InMemoryAlertChannelDeliveryStateStore();
        var sut = Create(outbox, out var breaker, enabled: true, channels: ["webhook"], circuitThreshold: 1, channelState: channelState);
        await channelState.RecordDeadLetterAsync(breaker.DeadLetterTrip(AlertChannelType.Webhook)!);

        (await sut.TryNotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None)).Should().BeFalse();

        await outbox.DidNotReceive().CommitEvaluationAsync(
            Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(), Arg.Any<IReadOnlyList<AlertOutboxEntry>>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryNotifyOnce_QueuesEveryConfiguredChannelOrStaysPending(bool channelConfigured)
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var channelState = new InMemoryAlertChannelDeliveryStateStore();
        var sut = Create(outbox, out var breaker, enabled: true, channels: channelConfigured ? ["webhook", "email"] : [],
            circuitThreshold: 1, channelState: channelState);
        await channelState.RecordDeadLetterAsync(breaker.DeadLetterTrip(AlertChannelType.Email)!);

        var accepted = await sut.TryNotifyOnceAsync(Notification(AlertSeverity.Critical), CancellationToken.None);

        accepted.Should().Be(channelConfigured);
        await outbox.Received(channelConfigured ? 1 : 0).CommitEvaluationAsync(
            Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].Channels.SequenceEqual(new[] { AlertChannelType.Webhook, AlertChannelType.Email })),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task TryNotify_AcceptedOrPreviouslyAcceptedIdentity_ReturnsTrue()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var sut = Create(outbox, out _, enabled: true, channels: ["webhook"]);
        (await sut.TryNotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None)).Should().BeTrue();
        outbox.CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(false));
        (await sut.TryNotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None)).Should().BeTrue();
    }

    [UnitTest]
    public async Task TryNotify_DisabledOrBelowThreshold_ReturnsFalseWithoutPersisting()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var disabled = Create(outbox, out _, enabled: false, channels: ["webhook"]);
        var filtered = Create(outbox, out _, enabled: true, channels: ["webhook"], minSeverity: AlertSeverity.Critical);
        (await disabled.TryNotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None)).Should().BeFalse();
        (await filtered.TryNotifyAsync(Notification(AlertSeverity.Warning), CancellationToken.None)).Should().BeFalse();
        await outbox.DidNotReceive().CommitEvaluationAsync(
            Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(), Arg.Any<IReadOnlyList<AlertOutboxEntry>>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task TryNotify_OutboxUnavailable_PropagatesFailureForDurableRetry()
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var sut = Create(outbox, out _, enabled: true, channels: ["webhook"]);
        outbox.CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ImmutableArray<bool>>(new InvalidOperationException("outbox unavailable")));
        var act = async () => await sut.TryNotifyAsync(Notification(AlertSeverity.Critical), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private static OpsNotification Notification(AlertSeverity severity)
        => new()
        {
            Source = "deploy-workflow",
            Severity = severity,
            Title = "Deploy Failed: op-1",
            Body = "Deploy operation 'op-1' reached terminal status Failed.",
            DedupeIdentifier = "op-1:Failed",
            JobId = "job-exact",
            OperationInstanceId = "opinst-exact",
            CorrelationId = "corr-exact",
            AuditId = "audit-exact",
            ProposalId = "proposal-exact",
        };

    private static OpsNotificationService Create(
        IAlertOutboxWriter outbox,
        out AlertChannelCircuitBreaker breaker,
        bool enabled,
        IReadOnlyList<string> channels,
        AlertSeverity minSeverity = AlertSeverity.Info,
        int circuitThreshold = 5,
        TimeProvider? time = null,
        IAlertChannelDeliveryStateStore? channelState = null)
    {
        outbox.CommitEvaluationAsync(
                Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
                Arg.Any<IReadOnlyList<AlertOutboxEntry>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => ImmutableArray.CreateRange(
                Enumerable.Repeat(true, call.ArgAt<IReadOnlyList<AlertOutboxEntry>>(1).Count)));

        var writer = new AlertDispatchWriter(outbox, TestTelemetry.CreateAlertPipelineMetrics(), NullLogger<AlertDispatchWriter>.Instance);

        var options = Options.Create(new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions
            {
                Enabled = enabled,
                Channels = channels,
                MinSeverity = minSeverity,
            },
            Dispatch = new AlertDispatchOptions
            {
                CircuitBreakerThreshold = circuitThreshold,
            },
        });

        breaker = AlertChannelGateTestServices.CreateBreaker(options, channelState);
        return new OpsNotificationService(writer, breaker, options, TestTelemetry.CreateAlertPipelineMetrics(), NullLogger<OpsNotificationService>.Instance, time);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

[Protocol(TestProtocols.TestQuality)]
public sealed class AlertDeliveryHealthTrackerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 5, 0, 0, TimeSpan.Zero);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecordDeliveryOutcomes_TransientThenPersistentFailureThenRecovery_TransitionsHealthState()
    {
        var tracker = new AlertDeliveryHealthTracker(persistentFailureThreshold: 3);

        tracker.RecordSuccess(AlertChannelType.AwsSns, Now);
        var healthy = tracker.GetSummary();
        healthy.IsDegraded.Should().BeFalse();
        healthy.TotalFailureCount.Should().Be(0);

        tracker.RecordFailure(AlertChannelType.AwsSns, Now.AddSeconds(10), "retryable");
        tracker.RecordFailure(AlertChannelType.AwsSns, Now.AddSeconds(20), "retryable");
        var transient = tracker.GetSummary();
        transient.IsDegraded.Should().BeTrue();
        transient.TotalFailureCount.Should().Be(2);
        transient.Sinks.Single().Status.Should().Be(AlertSinkHealthStatus.Degraded);
        transient.Sinks.Single().ConsecutiveFailureCount.Should().Be(2);

        tracker.RecordFailure(AlertChannelType.AwsSns, Now.AddSeconds(30), "exhausted");
        var persistent = tracker.GetSummary();
        persistent.IsDegraded.Should().BeTrue();
        persistent.TotalFailureCount.Should().Be(3);
        persistent.Sinks.Single().Status.Should().Be(AlertSinkHealthStatus.Unhealthy);
        persistent.Sinks.Single().LastFailureAt.Should().Be(Now.AddSeconds(30));

        tracker.RecordSuccess(AlertChannelType.AwsSns, Now.AddSeconds(40));
        var recovered = tracker.GetSummary();
        recovered.IsDegraded.Should().BeFalse();
        recovered.Sinks.Single().Status.Should().Be(AlertSinkHealthStatus.Healthy);
        recovered.Sinks.Single().ConsecutiveFailureCount.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecordFailure_SanitizesFailureClass_DoesNotRetainSecretsOrUrls()
    {
        var tracker = new AlertDeliveryHealthTracker();

        tracker.RecordFailure(
            AlertChannelType.Slack,
            Now,
            "https://secret.example/token=abc");

        var sink = tracker.GetSummary().Sinks.Single();
        sink.LastFailureClass.Should().NotContain("://");
        sink.LastFailureClass.Should().NotContain("=");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecordConfigurationSelfCheck_ValidSinks_ReportsNoMisconfiguration()
    {
        var tracker = new AlertDeliveryHealthTracker();
        var options = new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                AwsSns = new AwsSnsChannelOptions { TopicArn = "arn:aws:sns:us-east-1:000000000000:honua-test-alerts" },
                AwsSqs = new AwsSqsChannelOptions { QueueUrl = "https://sqs.us-east-1.amazonaws.com/000000000000/honua-test-queue" },
            },
        };

        var invalid = tracker.RecordConfigurationSelfCheck(options, Now);

        invalid.Should().BeEmpty();
        tracker.GetSummary().IsDegraded.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecordConfigurationSelfCheck_InvalidSinks_MarksMisconfiguredWithoutLeakingValues()
    {
        var tracker = new AlertDeliveryHealthTracker();
        var secretSns = "not-an-arn-secret-value";
        var secretSqs = "http://insecure.internal/secret-queue";
        var options = new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                AwsSns = new AwsSnsChannelOptions { TopicArn = secretSns },
                AwsSqs = new AwsSqsChannelOptions { QueueUrl = secretSqs },
            },
        };

        var invalid = tracker.RecordConfigurationSelfCheck(options, Now);

        invalid.Should().BeEquivalentTo([AlertChannelType.AwsSns, AlertChannelType.AwsSqs]);
        var summary = tracker.GetSummary();
        summary.IsDegraded.Should().BeTrue();
        summary.Sinks.Should().AllSatisfy(s =>
        {
            s.Status.Should().Be(AlertSinkHealthStatus.Misconfigured);
            s.LastFailureClass.Should().Be("misconfigured");
        });
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsFindingsService_DegradedAndMisconfiguredAlertSinks_EmitsFindings()
    {
        var tracker = new AlertDeliveryHealthTracker(persistentFailureThreshold: 2);
        tracker.RecordFailure(AlertChannelType.AwsSns, Now, "retryable");
        tracker.RecordMisconfigured(AlertChannelType.AwsSqs, Now);

        var alertHealth = Substitute.For<IAlertDispatchHealth>();
        var preflight = Substitute.For<IDeployPreflightProbe>();
        preflight.ProbeAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new DeployPreflightSnapshot
            {
                Status = "ready",
                ReadyForCoordinatedDeploy = true,
                Message = "ready",
                Readiness = new DeployPreflightReadinessSnapshot { IsReady = true, StatusCode = 200, Message = "Ready" },
                Migration = new DeployPreflightMigrationSnapshot { LifecycleStatus = "Succeeded" },
            });

        var findingsService = new OpsFindingsService(
            Substitute.For<IOptionsMonitor<OpsFindingsOptions>>().AlsoConfigure(new OpsFindingsOptions()),
            Substitute.For<IOptionsMonitor<ControlPlaneOptions>>().AlsoConfigure(new ControlPlaneOptions()),
            alertHealth,
            preflight,
            extendedSignals: new OpsFindingsExtendedSignals { DeliveryHealth = tracker });

        var findings = await findingsService.EvaluateAsync(CancellationToken.None);

        var deliveryFindings = findings
            .Where(static f => f.Rule == OpsFindingsService.RuleAlertDeliveryDegraded)
            .ToArray();
        deliveryFindings.Should().HaveCount(2);
        deliveryFindings.Should().Contain(f => f.Subject.Channel == "aws_sns" && f.Severity == OpsFindingSeverity.Warning);
        deliveryFindings.Should().Contain(f => f.Subject.Channel == "aws_sqs" && f.Severity == OpsFindingSeverity.Critical);
        OpsFindingEvidenceMap.RequiredSourceIds(OpsFindingsService.RuleAlertDeliveryDegraded)
            .Should().ContainSingle(EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch);
    }
}

file static class MonitorStubExtensions
{
    public static IOptionsMonitor<T> AlsoConfigure<T>(this IOptionsMonitor<T> monitor, T value)
    {
        monitor.CurrentValue.Returns(value);
        return monitor;
    }
}

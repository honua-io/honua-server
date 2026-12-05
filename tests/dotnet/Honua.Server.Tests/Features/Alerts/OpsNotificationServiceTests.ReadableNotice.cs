// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Alerts;
using Honua.Alerts.Ops;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class OpsNotificationServiceTests
{
    private static readonly DateTimeOffset LatencyOpenSince = new(2026, 12, 3, 22, 15, 0, TimeSpan.Zero);

    [UnitTest]
    public async Task LatencyReminder_EmailText_IsPlainLanguageWithAnAbsoluteConsoleLink()
    {
        var envelope = await PersistLatencyReminderAsync("https://maps.example.org/console");

        var email = EmailAlertDeliverySink.BuildContent(envelope);

        email.Subject.Should().Be("[Honua] maps.example.org - Warning: Admin requests are slow");
        email.Body.Should().StartWith("Honua at maps.example.org: Admin requests are slow")
            .And.Contain("Over the last 15 minutes, 99% of Admin requests took up to 9 s (target under 5 s)")
            .And.Contain("Severity: Warning")
            .And.Contain("Open since: 2026-12-03 22:15 UTC")
            .And.Contain("What to do: Open the finding, check its evidence and decide what to change.")
            .And.Contain("Open the Findings page under Operate: https://maps.example.org/console/operate/copilot#finding-")
            .And.NotContainAny("{", "}", "null");
        email.Body.Split('\n').Where(line => !line.Contains("https://", StringComparison.Ordinal))
            .Should().NotContain(line => line.Contains("copilot", StringComparison.OrdinalIgnoreCase)
                || line.Contains("serving-latency-slo", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task LatencyReminder_WithoutConsoleAddress_SaysWhereToLookInsteadOfALink()
    {
        var envelope = await PersistLatencyReminderAsync(consoleBaseUrl: null);

        var email = EmailAlertDeliverySink.BuildContent(envelope);

        email.Subject.Should().Be("[Honua] Warning: Admin requests are slow");
        email.Body.Should().Contain("Where to look: sign in to the Honua Console and open the Findings page under Operate.")
            .And.NotContainAny("http", "/operate", "{", "null");
    }

    [UnitTheory]
    [InlineData("Production", "https://maps.example.org/console/")]
    [InlineData("Development", "http://localhost:8080/console/")]
    public void ConsoleBaseUrl_AbsoluteHttpsOrLocalDevelopment_IsAccepted(string environmentName, string url)
        => ValidateConsoleBaseUrl(environmentName, url).Succeeded.Should().BeTrue();

    [UnitTheory]
    [InlineData("Production", "http://maps.example.org/console/")]
    [InlineData("Production", "/console/")]
    [InlineData("Production", "https://maps.example.org/console?tenant=x")]
    public void ConsoleBaseUrl_PlainHttpRelativeOrWithQuery_IsRejectedOutsideDevelopment(string environmentName, string url)
        => ValidateConsoleBaseUrl(environmentName, url).Failed.Should().BeTrue();

    private static ValidateOptionsResult ValidateConsoleBaseUrl(string environmentName, string url)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);
        return new OpsConsoleAddressValidator(environment)
            .Validate(null, new AlertOptions { Ops = new AlertOpsOptions { ConsoleBaseUrl = url } });
    }

    private static async Task<AlertEventEnvelope> PersistLatencyReminderAsync(string? consoleBaseUrl)
    {
        var outbox = Substitute.For<IAlertOutboxWriter>();
        IReadOnlyList<AlertOutboxEntry> persisted = [];
        outbox.CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
                Arg.Do<IReadOnlyList<AlertOutboxEntry>>(entries => persisted = entries), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(true));
        var options = Options.Create(new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["email"], ConsoleBaseUrl = consoleBaseUrl },
        });
        var service = new OpsNotificationService(
            new AlertDispatchWriter(outbox, TestTelemetry.CreateAlertPipelineMetrics(), NullLogger<AlertDispatchWriter>.Instance),
            new AlertChannelCircuitBreaker(options), options, TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<OpsNotificationService>.Instance);

        (await service.TryNotifyAsync(LatencyReminder(), CancellationToken.None)).Should().BeTrue();
        return persisted.Should().ContainSingle().Which.AlertEvent;
    }

    private static OpsNotification LatencyReminder()
    {
        var slowAdmin = new OpsHealthLatencyPoint
        {
            Protocol = "Admin",
            RequestCount = 30,
            ErrorCount = 0,
            P50Ms = 900,
            P95Ms = 6_000,
            P99Ms = 9_000,
            MaxMs = 9_500,
        };
        var finding = ServingLatencyBreachDetector.ToFinding(slowAdmin, new OpsFindingsOptions(), LatencyOpenSince);
        var schedule = new OpsNotificationSchedule
        {
            Source = "finding",
            SubjectId = finding.Id,
            EpisodeId = Guid.NewGuid(),
            FirstSeenAt = LatencyOpenSince,
            Severity = OpsFindingSeverity.Warning,
            NoticeNumber = 0,
            Revision = 1,
        };
        return OpsReminderNotices.ForFinding(schedule, finding);
    }
}

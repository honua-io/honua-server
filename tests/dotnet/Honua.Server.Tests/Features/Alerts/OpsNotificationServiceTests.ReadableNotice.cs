// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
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
            .And.Contain("Reminders: Acknowledge or resolve the finding in the Honua Console to stop reminders. Reminders repeat every 24 hours while this finding remains open.")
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

    [UnitTest]
    public async Task LatencyReminder_CriticalFinding_IncludesEscalatingReminderCadence()
    {
        var envelope = await PersistLatencyReminderAsync("https://maps.example.org/console", OpsFindingSeverity.Critical);

        var email = EmailAlertDeliverySink.BuildContent(envelope);

        email.Body.Should().Contain("Reminders: Acknowledge or resolve the finding in the Honua Console to stop reminders. Reminders repeat at 30 minutes, 2 hours, and every 12 hours while this finding remains open.");
    }

    [UnitTest]
    public async Task LatencyReminder_SlackAndTeams_MatchEmailFields()
    {
        var envelope = await PersistLatencyReminderAsync("https://maps.example.org/console");

        var slackBody = await DeliverToSlackAsync(envelope);
        slackBody.Should().Contain("maps.example.org")
            .And.Contain("2026-12-03 22:15 UTC")
            .And.Contain("Open the finding, check its evidence and decide what to change.")
            .And.Contain("https://maps.example.org/console/operate/copilot#finding-")
            .And.Contain("Acknowledge or resolve the finding in the Honua Console to stop reminders.");

        var teamsBody = await DeliverToTeamsAsync(envelope);
        teamsBody.Should().Contain("maps.example.org")
            .And.Contain("2026-12-03 22:15 UTC")
            .And.Contain("Open the finding, check its evidence and decide what to change.")
            .And.Contain("https://maps.example.org/console/operate/copilot#finding-")
            .And.Contain("Acknowledge or resolve the finding in the Honua Console to stop reminders.");
    }

    private static async Task<string> DeliverToSlackAsync(AlertEventEnvelope envelope)
    {
        using var handler = new CaptureWebhookHandler();
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("alerts-slack").Returns(client);
        var options = Options.Create(new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Slack = new SlackChannelOptions { WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/services/T00/B00/xxx" }
            }
        });
        var sink = new SlackAlertDeliverySink(factory, options);
        var result = await sink.DeliverAsync(AlertTestFixtures.CreateDispatchItem(AlertChannelType.Slack), envelope);
        result.Succeeded.Should().BeTrue();
        return handler.LastBody!;
    }

    private static async Task<string> DeliverToTeamsAsync(AlertEventEnvelope envelope)
    {
        using var handler = new CaptureWebhookHandler();
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("alerts-teams").Returns(client);
        var options = Options.Create(new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Teams = new TeamsChannelOptions { WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/webhook/xxx" }
            }
        });
        var sink = new TeamsAlertDeliverySink(factory, options);
        var result = await sink.DeliverAsync(AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams), envelope);
        result.Succeeded.Should().BeTrue();
        return handler.LastBody!;
    }

    private sealed class CaptureWebhookHandler : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static async Task<AlertEventEnvelope> PersistLatencyReminderAsync(
        string? consoleBaseUrl,
        OpsFindingSeverity severity = OpsFindingSeverity.Warning)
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
            AlertChannelGateTestServices.CreateBreaker(options), options, TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<OpsNotificationService>.Instance);

        (await service.TryNotifyAsync(LatencyReminder(severity), CancellationToken.None)).Should().BeTrue();
        return persisted.Should().ContainSingle().Which.AlertEvent;
    }

    internal static OpsNotification LatencyReminder(OpsFindingSeverity severity)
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
            Severity = severity,
            NoticeNumber = 0,
            Revision = 1,
        };
        return OpsReminderNotices.ForFinding(schedule, finding);
    }
}

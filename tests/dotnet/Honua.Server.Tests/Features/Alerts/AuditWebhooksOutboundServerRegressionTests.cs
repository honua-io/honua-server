// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Server.Features.Infrastructure.AuditLog.Export;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AuditWebhooksOutboundServerRegressionTests
{
    [UnitTest]
    public async Task DigestFlush_UnexpectedException_DoesNotLeakExceptionMessage()
    {
        const string secretMessage = "connection refused to https://secret-host.internal/token=abc123";
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var item = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with { DispatchId = 91, EventId = 901 };
        dispatchStore.ClaimPendingDigestAsync(2, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([item]);
        eventStore.GetAsync(901, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-901"));

        using var httpClient = new HttpClient(new ThrowingHandler(new HttpRequestException(secretMessage)));
        using var provider = BuildDigestServiceProvider(dispatchStore, eventStore);
        using var service = CreateDigestService(provider, httpClient);

        await service.FlushAsync(CancellationToken.None);

        await dispatchStore.Received(1).MarkFailedAsync(
            91,
            item.ClaimToken,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<DateTimeOffset>(),
            Arg.Any<bool>(),
            Arg.Is<string?>(error => error != null && !error.Contains("secret-host") && !error.Contains("abc123")),
            Arg.Any<CancellationToken>());
    }

    private static ServiceProvider BuildDigestServiceProvider(
        IAlertDispatchStore dispatchStore,
        IAlertEventStore eventStore)
    {
        var services = new ServiceCollection();
        services.AddSingleton(dispatchStore);
        services.AddSingleton(eventStore);
        return services.BuildServiceProvider();
    }

    private static DigestFlushBackgroundService CreateDigestService(
        IServiceProvider provider,
        HttpClient httpClient)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("alerts-digest").Returns(httpClient);
        var options = Options.Create(new AlertOptions
        {
            Enabled = true,
            Dispatch = new AlertDispatchOptions
            {
                Digest = new DigestAlertOptions
                {
                    WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/digest",
                    WebhookSecret = "secret",
                    MaxBatchSize = 2
                }
            }
        });
        return new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            factory,
            options,
            NullLogger<DigestFlushBackgroundService>.Instance);
    }

    [UnitTest]
    public void EmailSink_BuildContent_SanitizesControlCharactersInSubject()
    {
        var opsEvent = AlertTestFixtures.CreateOpsAlertEvent(title: "Deploy\r\nBcc: evil@example.test\tfailed");

        var content = EmailAlertDeliverySink.BuildContent(opsEvent);

        content.Subject.Should().NotContain("\r");
        content.Subject.Should().NotContain("\n");
        content.Subject.Should().NotContain("\t");
    }

    [UnitTest]
    public async Task EmailSink_WhitespaceDestination_FallsBackToDefaultRecipient()
    {
        var options = new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Email = new EmailChannelOptions
                {
                    SmtpHost = "192.0.2.1",
                    SmtpPort = 25,
                    FromAddress = "alerts@example.com",
                    DefaultRecipient = "default@example.com",
                    UseSsl = false
                }
            }
        };
        var sink = new EmailAlertDeliverySink(Options.Create(options));
        var item = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Email, destination: "   ");
        var evt = AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-1\r\nBcc: evil@example.test");

        var result = await sink.DeliverAsync(item, evt);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().NotContain("recipient");
    }

    [UnitTest]
    public async Task SlackSink_WhitespaceDestination_FallsBackToConfiguredWebhookUrl()
    {
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("alerts-slack").Returns(client);
        var fallback = AlertTestFixtures.RoutableWebhookBaseUrl + "/services/slack";
        var options = Options.Create(new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Slack = new SlackChannelOptions { WebhookUrl = fallback }
            }
        });
        var sink = new SlackAlertDeliverySink(factory, options);
        var item = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Slack, destination: "   ");

        var result = await sink.DeliverAsync(item, AlertTestFixtures.CreateAlertEvent());

        result.Succeeded.Should().BeTrue();
        handler.LastRequestUri.Should().Be(new Uri(fallback));
    }

    [UnitTest]
    public async Task TeamsSink_WhitespaceDestination_FallsBackToConfiguredWebhookUrl()
    {
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("alerts-teams").Returns(client);
        var fallback = AlertTestFixtures.RoutableWebhookBaseUrl + "/services/teams";
        var options = Options.Create(new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Teams = new TeamsChannelOptions { WebhookUrl = fallback }
            }
        });
        var sink = new TeamsAlertDeliverySink(factory, options);
        var item = AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams, destination: "   ");

        var result = await sink.DeliverAsync(item, AlertTestFixtures.CreateAlertEvent());

        result.Succeeded.Should().BeTrue();
        handler.LastRequestUri.Should().Be(new Uri(fallback));
    }

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void AlertAdmin_TryReadDouble_RejectsNonFiniteStringValues(string rawValue)
    {
        using var doc = JsonDocument.Parse($"\"{rawValue}\"");

        var ok = Honua.Server.Features.Admin.AlertAdminEndpoints.TryReadDouble(doc.RootElement, out _);

        ok.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public async Task DefaultAlertEvaluator_ThresholdWithNonFiniteValue_ReturnsNoEvent(string rawValue)
    {
        var evaluator = new DefaultAlertEvaluator();
        var rule = new AlertRuleDefinition
        {
            RuleId = 1,
            ServiceId = "svc",
            LayerId = 1,
            RuleName = "non-finite",
            TriggerType = AlertTriggerType.Threshold,
            ConditionsJson = $"{{\"field\":\"temp\",\"operator\":\"!=\",\"value\":\"{rawValue}\"}}",
            CooldownSeconds = 0,
            Severity = AlertSeverity.Warning,
            EditionRequired = AlertEdition.Pro,
            Channels = [AlertChannelType.Webhook],
            IsActive = true
        };
        var feature = new Feature
        {
            Id = 10,
            ObjectId = 10,
            Geometry = null,
            Attributes = ImmutableDictionary.CreateRange<string, object?>(
                [new KeyValuePair<string, object?>("temp", 42.0)])
        };
        var change = new AlertChange
        {
            LayerId = 1,
            ObjectId = 10,
            Generation = 1,
            Operation = AlertChangeOperation.Update,
            ChangedAt = DateTimeOffset.UtcNow
        };

        var result = await evaluator.EvaluateAsync(change, feature, rule, zone: null, currentState: null, DateTimeOffset.UtcNow);

        result.Events.Should().BeEmpty();
    }

    [UnitTest]
    public void AuditHttpResultMapper_FromTransportException_DoesNotLeakExceptionMessage()
    {
        const string secretMessage = "ssl handshake failed for internal-siem.local:8088 token=xyz";

        var result = AuditHttpResultMapper.FromTransportException("splunk-hec", new HttpRequestException(secretMessage));

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeTrue();
        result.Error.Should().NotContain("internal-siem.local");
        result.Error.Should().NotContain("xyz");
    }

    [UnitTest]
    public async Task SyslogAuditSink_SocketAndIoFailure_DoNotLeakExceptionMessage()
    {
        var options = new SyslogSinkOptions { Enabled = true, Host = "syslog.example", Port = 514 };
        var events = new[]
        {
            new AuditEvent
            {
                Timestamp = new DateTimeOffset(2026, 5, 20, 12, 0, 0, TimeSpan.Zero),
                EventType = AuditEventType.AdminAction,
                Actor = "admin",
                ActorType = AuditActorType.UserId,
                ResourceType = "layer",
                ResourceId = "roads",
                Action = "layer.update",
                Outcome = AuditOutcome.Success,
                CorrelationId = "corr-1"
            }
        };

        var socketResult = await new SyslogAuditSink(options, new ThrowingTransport(new SocketException(111))).SendAsync(events, CancellationToken.None);
        var ioResult = await new SyslogAuditSink(options, new ThrowingTransport(new IOException("secret-internal-path"))).SendAsync(events, CancellationToken.None);

        socketResult.Succeeded.Should().BeFalse();
        socketResult.Retryable.Should().BeTrue();
        socketResult.Error.Should().NotContain("Connection refused");
        ioResult.Succeeded.Should().BeFalse();
        ioResult.Retryable.Should().BeTrue();
        ioResult.Error.Should().NotContain("secret-internal-path");
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(exception);
    }

    private sealed class ThrowingTransport(Exception exception) : ISyslogTransport
    {
        public Task SendAsync(byte[] datagram, CancellationToken ct) => Task.FromException(exception);
    }
}

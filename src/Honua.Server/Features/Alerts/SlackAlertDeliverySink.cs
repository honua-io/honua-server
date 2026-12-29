// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Configuration;
using Honua.Infrastructure.Events;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal sealed partial class SlackAlertDeliverySink : IAlertDeliverySink
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AlertDeliveryOptions _options;
    private readonly ILogger<SlackAlertDeliverySink>? _logger;
    private readonly AlertDestinationGuard _destinationGuard;

    public SlackAlertDeliverySink(
        IHttpClientFactory httpClientFactory,
        IOptions<AlertDeliveryOptions> options,
        ILogger<SlackAlertDeliverySink>? logger = null,
        AlertDestinationGuard? destinationGuard = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
        _destinationGuard = destinationGuard ?? new AlertDestinationGuard();
    }

    public AlertChannelType ChannelType => AlertChannelType.Slack;

    public async Task<AlertDeliveryResult> DeliverAsync(
        AlertDispatchItem dispatchItem,
        AlertEventEnvelope alertEvent,
        CancellationToken cancellationToken = default)
    {
        var slackOptions = _options.Dispatch.Slack;
        if (slackOptions is null || string.IsNullOrWhiteSpace(slackOptions.WebhookUrl))
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "Slack webhook URL is not configured."
            };
        }

        var webhookUrl = string.IsNullOrWhiteSpace(dispatchItem.Destination)
            ? slackOptions.WebhookUrl
            : dispatchItem.Destination;

        try
        {
            var destinationCheck = await _destinationGuard
                .CheckAsync(webhookUrl, "Slack webhook URL", cancellationToken)
                .ConfigureAwait(false);

            if (!destinationCheck.IsAllowed)
            {
                return new AlertDeliveryResult
                {
                    Succeeded = false,
                    Retryable = destinationCheck.Retryable,
                    Error = destinationCheck.Error
                };
            }

            var color = alertEvent.Severity switch
            {
                AlertSeverity.Critical => "#dc3545",
                AlertSeverity.Warning => "#ffc107",
                _ => "#17a2b8"
            };

            var attachment = OpsNotificationPresentation.TryResolve(alertEvent) is { } ops
                ? BuildOpsAttachment(alertEvent, ops, color)
                : BuildGisAttachment(alertEvent, color);

            var payload = JsonSerializer.Serialize(
                new SlackAlertPayload { Attachments = [attachment] },
                AlertDeliveryJsonContext.Default.SlackAlertPayload);

            using var request = new HttpRequestMessage(HttpMethod.Post, destinationCheck.Uri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            var client = _httpClientFactory.CreateClient("alerts-slack");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return new AlertDeliveryResult { Succeeded = true, Retryable = false };
            }

            var status = (int)response.StatusCode;
            var retryable = status >= 500 || status is 408 or 429 || WebhookDeliveryHelper.IsEndpointRefusal(status);
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = retryable,
                Error = $"Slack webhook responded with {status}."
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentional catch-all: this is a best-effort per-alert delivery attempt inside the
        // alert dispatch pipeline; any unexpected failure (network, serialization, etc.) must
        // be reported as a retryable delivery failure rather than throwing out of the sink.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_logger is not null)
            {
                LogDeliveryFailed(_logger, alertEvent.DedupeKey, ex);
            }
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = true,
                Error = "Slack delivery failed."
            };
        }
    }

    private static SlackAlertAttachment BuildGisAttachment(AlertEventEnvelope alertEvent, string color)
    {
        var statusEmoji = alertEvent.IncidentStatus switch
        {
            AlertIncidentStatus.Started => ":red_circle:",
            AlertIncidentStatus.Ongoing => ":large_orange_circle:",
            AlertIncidentStatus.Ended => ":white_check_mark:",
            _ => ":bell:"
        };

        return new SlackAlertAttachment
        {
            Color = color,
            Fallback = $"Honua Alert: {alertEvent.TriggerType} ({alertEvent.Severity})",
            Title = $"{statusEmoji} Honua Alert: {alertEvent.TriggerType}",
            Text = $"*Severity:* {alertEvent.Severity}\n*Status:* {alertEvent.IncidentStatus}\n*Rule:* {alertEvent.RuleId}\n*Layer:* {alertEvent.LayerId} / Feature: {alertEvent.ObjectId}",
            Footer = "Honua Alerts",
            Timestamp = alertEvent.OccurredAt.ToUnixTimeSeconds()
        };
    }

    private static SlackAlertAttachment BuildOpsAttachment(
        AlertEventEnvelope alertEvent,
        OpsAlertPayload ops,
        string color)
    {
        var text = new StringBuilder();
        text.Append("*Severity:* ").Append(alertEvent.Severity).Append("\n*Source:* ").Append(EscapeMrkdwn(ops.Source));
        AppendOpsDetails(text, ops);

        var titlePrefix = string.IsNullOrWhiteSpace(ops.InstallName) ? string.Empty : $"{EscapeMrkdwn(ops.InstallName)} - ";
        return new SlackAlertAttachment
        {
            Color = color,
            Fallback = OpsNotificationPresentation.Subject(ops),
            Title = $"{OpsNotificationPresentation.SeverityEmoji(alertEvent.Severity)} {titlePrefix}{EscapeMrkdwn(ops.Title)}",
            Text = text.ToString(),
            Footer = "Honua Ops",
            Timestamp = alertEvent.OccurredAt.ToUnixTimeSeconds()
        };
    }

    private static void AppendOpsDetails(StringBuilder text, OpsAlertPayload ops)
    {
        if (!string.IsNullOrWhiteSpace(ops.InstallName))
        {
            text.Append("\n*Instance:* ").Append(EscapeMrkdwn(ops.InstallName));
        }

        if (ops.OpenSince is { } openSince)
        {
            text.Append("\n*Open since:* ").Append(OpsNotificationPresentation.FormatOpenSince(openSince));
        }

        if (!string.IsNullOrWhiteSpace(ops.Body))
        {
            text.Append('\n').Append(EscapeMrkdwn(ops.Body));
        }

        if (!string.IsNullOrWhiteSpace(ops.WhatToDo))
        {
            text.Append("\n*What to do:* ").Append(EscapeMrkdwn(ops.WhatToDo));
        }

        AppendOpsConsoleLine(text, ops);
        if (!string.IsNullOrWhiteSpace(ops.ReminderGuidance))
        {
            text.Append("\n*Reminders:* ").Append(EscapeMrkdwn(ops.ReminderGuidance));
        }

        var attributes = OpsNotificationPresentation.FormatAttributes(ops.Attributes, "\n");
        if (attributes.Length > 0)
        {
            text.Append('\n').Append(EscapeMrkdwn(attributes));
        }
    }

    private static void AppendOpsConsoleLine(StringBuilder text, OpsAlertPayload ops)
    {
        if (!string.IsNullOrWhiteSpace(ops.ConsoleUrl))
        {
            text.Append("\n*Open ").Append(EscapeMrkdwn(ops.ConsolePage ?? "the Honua Console")).Append(":* <").Append(ops.ConsoleUrl).Append('>');
        }
        else if (!string.IsNullOrWhiteSpace(ops.ConsolePage))
        {
            text.Append("\n*Where to look:* sign in to the Honua Console and open ").Append(EscapeMrkdwn(ops.ConsolePage)).Append('.');
        }
    }

    private static string EscapeMrkdwn(string value)
        => value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    [LoggerMessage(EventId = 9442, Level = LogLevel.Warning, Message = "Slack alert delivery failed for event {DedupeKey}.")]
    private static partial void LogDeliveryFailed(ILogger logger, string dedupeKey, Exception exception);
}

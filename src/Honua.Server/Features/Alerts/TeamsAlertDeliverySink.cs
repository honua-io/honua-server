// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Configuration;
using Honua.Infrastructure.Events;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal sealed partial class TeamsAlertDeliverySink : IAlertDeliverySink
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AlertDeliveryOptions _options;
    private readonly ILogger<TeamsAlertDeliverySink>? _logger;
    private readonly AlertDestinationGuard _destinationGuard;

    public TeamsAlertDeliverySink(
        IHttpClientFactory httpClientFactory,
        IOptions<AlertDeliveryOptions> options,
        ILogger<TeamsAlertDeliverySink>? logger = null,
        AlertDestinationGuard? destinationGuard = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
        _destinationGuard = destinationGuard ?? new AlertDestinationGuard();
    }

    public AlertChannelType ChannelType => AlertChannelType.MicrosoftTeams;

    public async Task<AlertDeliveryResult> DeliverAsync(
        AlertDispatchItem dispatchItem,
        AlertEventEnvelope alertEvent,
        CancellationToken cancellationToken = default)
    {
        var teamsOptions = _options.Dispatch.Teams;
        if (teamsOptions is null || string.IsNullOrWhiteSpace(teamsOptions.WebhookUrl))
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "Microsoft Teams webhook URL is not configured."
            };
        }

        var webhookUrl = string.IsNullOrWhiteSpace(dispatchItem.Destination)
            ? teamsOptions.WebhookUrl
            : dispatchItem.Destination;

        try
        {
            var destinationCheck = await _destinationGuard
                .CheckAsync(webhookUrl, "Teams webhook URL", cancellationToken)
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

            var themeColor = alertEvent.Severity switch
            {
                AlertSeverity.Critical => "dc3545",
                AlertSeverity.Warning => "ffc107",
                _ => "17a2b8"
            };

            // Use Office 365 Connector card format (MessageCard) for broad compatibility.
            var ops = OpsNotificationPresentation.TryResolve(alertEvent);
            var summary = ops is null
                ? $"Honua Alert: {alertEvent.TriggerType} ({alertEvent.Severity})"
                : OpsNotificationPresentation.Subject(ops);

            var payload = JsonSerializer.Serialize(
                new TeamsAlertPayload
                {
                    Type = "MessageCard",
                    Context = "https://schema.org/extensions",
                    ThemeColor = themeColor,
                    Summary = summary,
                    Sections = [ops is null ? BuildGisSection(alertEvent) : BuildOpsSection(alertEvent, ops)]
                },
                AlertDeliveryJsonContext.Default.TeamsAlertPayload);

            using var request = new HttpRequestMessage(HttpMethod.Post, destinationCheck.Uri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            var client = _httpClientFactory.CreateClient("alerts-teams");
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
                Error = $"Teams webhook responded with {status}."
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentional broad catch: this is a best-effort webhook delivery attempt; any failure
        // (network, DNS, TLS, unexpected exception) is logged and reported as a retryable delivery
        // failure rather than propagated.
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
                Error = "Teams delivery failed."
            };
        }
    }

    private static TeamsAlertSection BuildGisSection(AlertEventEnvelope alertEvent) => new()
    {
        ActivityTitle = $"Honua Alert: {alertEvent.TriggerType}",
        ActivitySubtitle = $"Incident {alertEvent.IncidentStatus}",
        Facts =
        [
            new TeamsAlertFact { Name = "Severity", Value = alertEvent.Severity.ToString() },
            new TeamsAlertFact { Name = "Status", Value = alertEvent.IncidentStatus.ToString() },
            new TeamsAlertFact { Name = "Rule ID", Value = alertEvent.RuleId.ToString(CultureInfo.InvariantCulture) },
            new TeamsAlertFact { Name = "Layer", Value = alertEvent.LayerId.ToString(CultureInfo.InvariantCulture) },
            new TeamsAlertFact { Name = "Feature", Value = alertEvent.ObjectId.ToString(CultureInfo.InvariantCulture) },
            new TeamsAlertFact { Name = "Occurred At", Value = alertEvent.OccurredAt.ToString("O") }
        ],
        Markdown = true
    };

    private static TeamsAlertSection BuildOpsSection(AlertEventEnvelope alertEvent, OpsAlertPayload ops)
    {
        var facts = new List<TeamsAlertFact>
        {
            new() { Name = "Severity", Value = alertEvent.Severity.ToString() },
            new() { Name = "Source", Value = EscapeMarkdown(ops.Source) }
        };

        AppendOpsFacts(facts, ops);
        if (ops.Attributes is not null)
        {
            foreach (var pair in ops.Attributes.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                facts.Add(new TeamsAlertFact { Name = EscapeMarkdown(pair.Key), Value = EscapeMarkdown(pair.Value) });
            }
        }

        facts.Add(new TeamsAlertFact { Name = "Occurred At", Value = alertEvent.OccurredAt.ToString("O") });

        var escapedTitle = EscapeMarkdown(ops.Title);
        var title = string.IsNullOrWhiteSpace(ops.InstallName) ? escapedTitle : $"{EscapeMarkdown(ops.InstallName)} - {escapedTitle}";
        return new TeamsAlertSection
        {
            ActivityTitle = title,
            ActivitySubtitle = EscapeMarkdown(string.IsNullOrWhiteSpace(ops.Body) ? ops.Source : ops.Body),
            Facts = [.. facts],
            Markdown = true
        };
    }

    private static void AppendOpsFacts(List<TeamsAlertFact> facts, OpsAlertPayload ops)
    {
        if (!string.IsNullOrWhiteSpace(ops.InstallName))
        {
            facts.Add(new TeamsAlertFact { Name = "Instance", Value = EscapeMarkdown(ops.InstallName) });
        }

        if (ops.OpenSince is { } openSince)
        {
            facts.Add(new TeamsAlertFact { Name = "Open Since", Value = OpsNotificationPresentation.FormatOpenSince(openSince) });
        }

        if (!string.IsNullOrWhiteSpace(ops.WhatToDo))
        {
            facts.Add(new TeamsAlertFact { Name = "What to Do", Value = EscapeMarkdown(ops.WhatToDo) });
        }

        if (!string.IsNullOrWhiteSpace(ops.ConsoleUrl))
        {
            facts.Add(new TeamsAlertFact { Name = "Console", Value = $"[{EscapeMarkdown(ops.ConsolePage ?? "Open Honua Console")}]({ops.ConsoleUrl})" });
        }
        else if (!string.IsNullOrWhiteSpace(ops.ConsolePage))
        {
            facts.Add(new TeamsAlertFact { Name = "Where to Look", Value = $"Sign in to the Honua Console and open {EscapeMarkdown(ops.ConsolePage)}." });
        }

        if (!string.IsNullOrWhiteSpace(ops.ReminderGuidance))
        {
            facts.Add(new TeamsAlertFact { Name = "Reminders", Value = EscapeMarkdown(ops.ReminderGuidance) });
        }
    }

    private static string EscapeMarkdown(string value)
        => value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal)
            .Replace("*", "\\*", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal);

    [LoggerMessage(EventId = 9443, Level = LogLevel.Warning, Message = "Microsoft Teams alert delivery failed for event {DedupeKey}.")]
    private static partial void LogDeliveryFailed(ILogger logger, string dedupeKey, Exception exception);
}

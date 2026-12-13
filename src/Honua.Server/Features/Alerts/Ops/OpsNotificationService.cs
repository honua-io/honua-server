// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Alerts.Ops;

internal sealed partial class OpsNotificationService
{
    private readonly AlertDispatchWriter _dispatchWriter;
    private readonly AlertChannelCircuitBreaker _circuitBreaker;
    private readonly AlertOptions _options;
    private readonly AlertPipelineMetrics _metrics;
    private readonly ILogger<OpsNotificationService> _logger;
    private readonly TimeProvider _time;

    public OpsNotificationService(
        AlertDispatchWriter dispatchWriter,
        AlertChannelCircuitBreaker circuitBreaker,
        IOptions<AlertOptions> options,
        AlertPipelineMetrics metrics,
        ILogger<OpsNotificationService> logger,
        TimeProvider? time = null)
    {
        _dispatchWriter = dispatchWriter ?? throw new ArgumentNullException(nameof(dispatchWriter));
        _circuitBreaker = circuitBreaker ?? throw new ArgumentNullException(nameof(circuitBreaker));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
    }

    // Preserve evidence even if ordinary event delivery has no available channel.
    public async Task NotifyAsync(OpsNotification notification, CancellationToken cancellationToken)
    {
        var channels = await ResolveEligibleChannelsAsync(notification, cancellationToken).ConfigureAwait(false);
        if (channels.HasValue)
        {
            await PersistNotificationAsync(notification, channels.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> TryNotifyAsync(OpsNotification notification, CancellationToken cancellationToken)
    {
        var channels = await ResolveEligibleChannelsAsync(notification, cancellationToken).ConfigureAwait(false);
        if (!channels.HasValue || channels.Value.IsDefaultOrEmpty)
        {
            return false;
        }
        await PersistNotificationAsync(notification, channels.Value, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<ImmutableArray<AlertChannelType>?> ResolveEligibleChannelsAsync(
        OpsNotification notification,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var ops = _options.Ops;
        if (!ops.Enabled)
        {
            _metrics.RecordOpsNotification(notification.Source, notification.Severity, "disabled");
            return null;
        }
        if ((int)notification.Severity < (int)ops.MinSeverity)
        {
            _metrics.RecordOpsNotification(notification.Source, notification.Severity, "below_min_severity");
            LogBelowMinSeverity(_logger, notification.Source, notification.Severity, ops.MinSeverity);
            return null;
        }
        return await ResolveChannelsAsync(ops.Channels, notification.Source, cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistNotificationAsync(OpsNotification notification, ImmutableArray<AlertChannelType> channels,
        CancellationToken cancellationToken)
    {
        var envelope = BuildEnvelope(notification, OpsConsoleAddress.Parse(_options.Ops.ConsoleBaseUrl));
        await _dispatchWriter
            .PersistAsync([], [new PendingAlertDispatch(envelope, channels)], cancellationToken)
            .ConfigureAwait(false);
        if (channels.IsDefaultOrEmpty)
        {
            _metrics.RecordOpsNotification(notification.Source, notification.Severity, "persisted_no_channel");
            LogPersistedWithoutChannel(_logger, notification.Source, notification.Severity, notification.DedupeIdentifier);
        }
        else
        {
            _metrics.RecordOpsNotification(notification.Source, notification.Severity, "enqueued");
            LogEnqueued(_logger, notification.Source, notification.Severity, channels.Length, notification.DedupeIdentifier);
        }
    }

    // Ops notices are the deployment's messages to its own operator, not the alerting product, so
    // alert-product channel entitlements do not apply: Community and Pro installs must reach the operator.
    private async Task<ImmutableArray<AlertChannelType>> ResolveChannelsAsync(
        IReadOnlyList<string> configured,
        string source,
        CancellationToken cancellationToken)
    {
        var builder = ImmutableArray.CreateBuilder<AlertChannelType>();
        var seen = new HashSet<AlertChannelType>();

        foreach (var name in configured)
        {
            if (!AlertChannelNames.TryParse(name, out var channelType) || !seen.Add(channelType))
            {
                continue;
            }

            // Skip a channel whose delivery circuit breaker is tripped open: enqueuing a dispatch
            // that is certain to dead-letter is exactly the storm this bounds. Recurring ops
            // notifications resume on the channel once a half-open probe confirms recovery.
            if (await _circuitBreaker.IsOpenAsync(channelType, cancellationToken).ConfigureAwait(false))
            {
                LogChannelCircuitOpen(_logger, source, channelType);
                continue;
            }

            builder.Add(channelType);
        }

        return builder.ToImmutable();
    }

    private AlertEventEnvelope BuildEnvelope(OpsNotification notification, OpsConsoleAddress? console)
    {
        var payload = new OpsAlertPayload
        {
            Source = notification.Source,
            Severity = notification.Severity.ToString(),
            Title = notification.Title,
            Body = notification.Body,
            InstallName = console?.InstallName,
            OpenSince = notification.OpenSince,
            WhatToDo = notification.WhatToDo,
            ConsoleUrl = notification.ConsolePage is { } page ? console?.Link(page) : null,
            ConsolePage = notification.ConsolePage?.Name,
            ReminderGuidance = notification.ReminderGuidance,
            Attributes = notification.Attributes,
            JobId = notification.JobId,
            OperationInstanceId = notification.OperationInstanceId,
            CorrelationId = notification.CorrelationId,
            AuditId = notification.AuditId,
            ProposalId = notification.ProposalId,
        };

        return new AlertEventEnvelope
        {
            // Dedupe on (source, identifier): the same terminal event enqueues once.
            DedupeKey = $"ops:{notification.Source}:{notification.DedupeIdentifier}",
            RuleId = 0,
            ZoneId = null,
            // ServiceId carries the ops source; rule/zone/object/layer/trigger are inert
            // placeholders for ops events (see AlertEventEnvelope.Source docs).
            ServiceId = notification.Source,
            LayerId = 0,
            ObjectId = 0,
            TriggerType = AlertTriggerType.Threshold,
            Generation = 0,
            Severity = notification.Severity,
            OccurredAt = _time.GetUtcNow(),
            PayloadJson = JsonSerializer.Serialize(payload, OpsNotificationJsonContext.Default.OpsAlertPayload),
            IncidentStatus = AlertIncidentStatus.Started,
            IncidentDurationMs = 0,
            Source = AlertEventSources.Ops,
            JobId = notification.JobId,
            OperationInstanceId = notification.OperationInstanceId,
            CorrelationId = notification.CorrelationId,
            AuditId = notification.AuditId,
            ProposalId = notification.ProposalId,
        };
    }

    [LoggerMessage(EventId = 9450, Level = LogLevel.Debug, Message = "Ops notification from {Source} ({Severity}) skipped: below minimum severity {MinSeverity}.")]
    private static partial void LogBelowMinSeverity(ILogger logger, string source, AlertSeverity severity, AlertSeverity minSeverity);

    [LoggerMessage(EventId = 9453, Level = LogLevel.Warning, Message = "Ops notification channel {ChannelType} for {Source} skipped: the delivery circuit breaker is open (channel is persistently failing).")]
    private static partial void LogChannelCircuitOpen(ILogger logger, string source, AlertChannelType channelType);

    [LoggerMessage(EventId = 9452, Level = LogLevel.Information, Message = "Ops notification from {Source} ({Severity}) enqueued to {ChannelCount} channel(s) (dedupe {DedupeIdentifier}).")]
    private static partial void LogEnqueued(ILogger logger, string source, AlertSeverity severity, int channelCount, string dedupeIdentifier);

    [LoggerMessage(EventId = 9454, Level = LogLevel.Warning, Message = "Ops notification from {Source} ({Severity}) persisted without a deliverable channel (dedupe {DedupeIdentifier}).")]
    private static partial void LogPersistedWithoutChannel(ILogger logger, string source, AlertSeverity severity, string dedupeIdentifier);
}

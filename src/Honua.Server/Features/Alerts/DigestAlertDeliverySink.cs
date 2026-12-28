// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using System.Globalization;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Configuration;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Events;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal sealed class DigestFlushScheduledTickHandler(DigestFlushBackgroundService service)
    : Honua.Core.Features.ControlPlane.Abstractions.IScheduledTickHandler
{
    public Honua.Core.Features.ControlPlane.Abstractions.ScheduledTickKind Kind
        => Honua.Core.Features.ControlPlane.Abstractions.ScheduledTickKind.DigestFlush;

    public Task RunTickAsync(CancellationToken cancellationToken = default)
        => service.FlushAsync(cancellationToken);
}

internal sealed partial class DigestFlushBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AlertOptions _options;
    private readonly ILogger<DigestFlushBackgroundService> _logger;
    private readonly AlertDestinationGuard _destinationGuard;
    private readonly TimeProvider _time;

    public DigestFlushBackgroundService(
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpClientFactory,
        IOptions<AlertOptions> options,
        ILogger<DigestFlushBackgroundService> logger,
        AlertDestinationGuard? destinationGuard = null,
        TimeProvider? time = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _destinationGuard = destinationGuard ?? new AlertDestinationGuard();
        _time = time ?? TimeProvider.System;
    }

    private static readonly TimeSpan UnentitledChannelRetryDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsDigestEnabled() || string.IsNullOrWhiteSpace(_options.Dispatch.Digest.WebhookUrl))
        {
            LogDisabled(_logger);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.Dispatch.Digest.FlushInterval, stoppingToken).ConfigureAwait(false);
                await FlushAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            // Intentionally generic: this is a long-running background digest-flush loop. A single
            // failed iteration must not kill the host's background service; log and keep polling.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogLoopFailed(_logger, ex);
            }
        }
    }

    private bool IsDigestEnabled() => _options.Enabled || _options.Ops.Enabled;

    private bool IsUndeliverableCustomerAlert(IAlertEditionPolicy? editionPolicy, AlertEventEnvelope alertEvent)
        => alertEvent.Source != AlertEventSources.Ops
            && (!_options.Enabled || (editionPolicy is not null && !editionPolicy.IsChannelAllowed(AlertChannelType.Digest)));

    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (!IsDigestEnabled() || string.IsNullOrWhiteSpace(_options.Dispatch.Digest.WebhookUrl))
        {
            return;
        }

        var now = _time.GetUtcNow();

        await using var scope = _scopeFactory.CreateAsyncScope();
        var editionPolicy = scope.ServiceProvider.GetService<IAlertEditionPolicy>();
        if (!_options.Ops.Enabled && editionPolicy is not null && !editionPolicy.IsChannelAllowed(AlertChannelType.Digest))
        {
            return;
        }

        var dispatchStore = scope.ServiceProvider.GetRequiredService<IAlertDispatchStore>();
        var eventStore = scope.ServiceProvider.GetRequiredService<IAlertEventStore>();
        var lifecycleStore = scope.ServiceProvider.GetService<IAlertLifecycleStore>();
        var secretProvider = scope.ServiceProvider.GetService<ISecretProvider>();

        var claimedItems = await dispatchStore
            .ClaimPendingDigestAsync(_options.Dispatch.Digest.MaxBatchSize, now, cancellationToken)
            .ConfigureAwait(false);

        if (claimedItems.Count == 0)
        {
            return;
        }

        var batchItems = new List<(AlertDispatchItem DispatchItem, AlertEventEnvelope Event)>(claimedItems.Count);
        foreach (var item in claimedItems)
        {
            var alertEvent = await eventStore.GetAsync(item.EventId, cancellationToken).ConfigureAwait(false);
            if (alertEvent is null)
            {
                await dispatchStore
                    .MarkFailedAsync(item.DispatchId, item.ClaimToken, now, now, deadLetter: true, "Alert event not found.", cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (IsUndeliverableCustomerAlert(editionPolicy, alertEvent))
            {
                await dispatchStore
                    .RescheduleAsync(item.DispatchId, item.ClaimToken, now.Add(UnentitledChannelRetryDelay), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (lifecycleStore is not null)
            {
                var lifecycle = await lifecycleStore.GetAsync(item.EventId, cancellationToken).ConfigureAwait(false);
                if (lifecycle?.SuppressedUntil is { } suppressedUntil && suppressedUntil > now)
                {
                    await dispatchStore
                        .RescheduleAsync(item.DispatchId, item.ClaimToken, suppressedUntil, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }
            }

            batchItems.Add((item, alertEvent));
        }

        if (batchItems.Count == 0)
        {
            return;
        }

        LogFlushing(_logger, batchItems.Count);

        var webhookUrl = _options.Dispatch.Digest.WebhookUrl!;
        var destinationCheck = await _destinationGuard
            .CheckAsync(webhookUrl, "Digest webhook URL", cancellationToken)
            .ConfigureAwait(false);

        if (!destinationCheck.IsAllowed)
        {
            await MarkBatchFailedAsync(
                batchItems,
                dispatchStore,
                now,
                destinationCheck.Retryable,
                destinationCheck.Error,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var (webhookSecret, secretError) = await ResolveSigningSecretAsync(secretProvider, cancellationToken).ConfigureAwait(false);
        if (secretError is not null)
        {
            await MarkBatchFailedAsync(
                batchItems,
                dispatchStore,
                now,
                retryable: true,
                secretError,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(webhookSecret))
        {
            await MarkBatchFailedAsync(
                batchItems,
                dispatchStore,
                now,
                retryable: false,
                "Digest webhook signing secret is not configured.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var payload = JsonSerializer.Serialize(
            batchItems.Select(static item => new DigestAlertPayloadItem
            {
                DedupeKey = item.Event.DedupeKey,
                RuleId = item.Event.RuleId,
                ZoneId = item.Event.ZoneId,
                ServiceId = item.Event.ServiceId,
                LayerId = item.Event.LayerId,
                ObjectId = item.Event.ObjectId,
                TriggerType = item.Event.TriggerType.ToString(),
                Severity = item.Event.Severity.ToString(),
                IncidentStatus = item.Event.IncidentStatus.ToString(),
                IncidentDurationMs = item.Event.IncidentDurationMs,
                OccurredAt = item.Event.OccurredAt,
                Payload = item.Event.PayloadJson
            }).ToArray(),
            AlertDeliveryJsonContext.Default.DigestAlertPayloadItemArray);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, destinationCheck.Uri)
            {
                Content = new StringContent(payload, Encoding.UTF8)
            };
            request.Content.Headers.ContentType = new("application/json");
            var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var signature = WebhookDeliveryHelper.ComputeSignature(webhookSecret, timestamp, payload);
            WebhookDeliveryHelper.AddValidatedHeader(request.Headers, "X-Honua-Digest-Count", batchItems.Count.ToString(CultureInfo.InvariantCulture));
            WebhookDeliveryHelper.AddValidatedHeader(request.Headers, "X-Honua-Event-Timestamp", timestamp);
            WebhookDeliveryHelper.AddValidatedHeader(request.Headers, "X-Honua-Signature", $"sha256={signature}");

            var client = _httpClientFactory.CreateClient("alerts-digest");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                foreach (var (dispatchItem, _) in batchItems)
                {
                    await dispatchStore.MarkDeliveredAsync(dispatchItem.DispatchId, dispatchItem.ClaimToken, now, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            var status = (int)response.StatusCode;
            var retryable = status >= 500 || status is 408 or 429 || WebhookDeliveryHelper.IsEndpointRefusal(status);
            await MarkBatchFailedAsync(
                batchItems,
                dispatchStore,
                now,
                retryable,
                $"Digest webhook responded with {status}.",
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentional broad catch: this is a best-effort webhook delivery attempt; any failure
        // (network, DNS, TLS, unexpected exception) marks the batch failed for retry rather than
        // crashing the background flush loop.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var error = ex is HttpRequestException
                ? "Digest delivery failed."
                : "Digest delivery could not be completed.";
            await MarkBatchFailedAsync(batchItems, dispatchStore, now, retryable: true, error, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task MarkBatchFailedAsync(
        IReadOnlyList<(AlertDispatchItem DispatchItem, AlertEventEnvelope Event)> batchItems,
        IAlertDispatchStore dispatchStore,
        DateTimeOffset attemptedAt,
        bool retryable,
        string? error,
        CancellationToken cancellationToken)
    {
        foreach (var (dispatchItem, _) in batchItems)
        {
            var nextAttempt = AlertDispatchRetryPolicy.ComputeNextAttempt(
                dispatchItem.Attempts + 1,
                attemptedAt,
                _options.Dispatch);

            // A retryable failure is still bounded by the dispatch item's MaxAttempts, so a
            // persistently unresolvable destination dead-letters instead of retrying forever.
            var exhausted = dispatchItem.Attempts + 1 >= dispatchItem.MaxAttempts || !retryable;

            await dispatchStore
                .MarkFailedAsync(dispatchItem.DispatchId, dispatchItem.ClaimToken, attemptedAt, nextAttempt, exhausted, error, cancellationToken)
                .ConfigureAwait(false);
        }

        LogBatchFailed(_logger, error ?? "Digest delivery failed.");
    }

    private async Task<(string? Value, string? Error)> ResolveSigningSecretAsync(
        ISecretProvider? secretProvider,
        CancellationToken cancellationToken)
    {
        var configured = _options.Dispatch.Digest.WebhookSecret;
        if (string.IsNullOrWhiteSpace(configured) || secretProvider is null || !secretProvider.IsSecretReference(configured))
        {
            return (configured, null);
        }

        string? resolved;
        try
        {
            resolved = await secretProvider.GetSecretAsync(configured, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, "Digest webhook signing secret could not be resolved.");
        }

        if (string.IsNullOrWhiteSpace(resolved))
        {
            return (null, "Digest webhook signing secret could not be resolved.");
        }

        return (resolved, null);
    }

    [LoggerMessage(EventId = 9430, Level = LogLevel.Information, Message = "Digest flush service is disabled.")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 9431, Level = LogLevel.Debug, Message = "Flushing digest batch of {Count} events.")]
    private static partial void LogFlushing(ILogger logger, int count);

    [LoggerMessage(EventId = 9432, Level = LogLevel.Warning, Message = "Digest batch delivery failed. Error={Error}.")]
    private static partial void LogBatchFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 9433, Level = LogLevel.Warning, Message = "Digest flush loop failed.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Azure;
using Azure.Messaging.EventGrid;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal sealed partial class AzureEventGridAlertDeliverySink : IAlertDeliverySink
{
    private readonly EventGridPublisherClient _client;
    private readonly AlertDeliveryOptions _options;
    private readonly ILogger<AzureEventGridAlertDeliverySink> _logger;

    public AzureEventGridAlertDeliverySink(
        EventGridPublisherClient client,
        IOptions<AlertDeliveryOptions> options,
        ILogger<AzureEventGridAlertDeliverySink> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public AlertChannelType ChannelType => AlertChannelType.AzureEventGrid;

    public async Task<AlertDeliveryResult> DeliverAsync(
        AlertDispatchItem dispatchItem,
        AlertEventEnvelope alertEvent,
        CancellationToken cancellationToken = default)
    {
        var eventGridOptions = _options.Dispatch.AzureEventGrid;
        if (eventGridOptions is null || string.IsNullOrWhiteSpace(eventGridOptions.TopicEndpoint))
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "Azure Event Grid topic endpoint is not configured."
            };
        }

        try
        {
            var response = await _client
                .SendEncodedCloudEventsAsync(AlertCloudEventEncoder.Encode(alertEvent), cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsError)
            {
                return new AlertDeliveryResult { Succeeded = true, Retryable = false };
            }

            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = IsRetryableStatus(response.Status),
                Error = $"Event Grid responded with {response.Status}."
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: catches transport/serialization failures beyond the
        // specific RequestFailedException statuses handled above. Logged and converted
        // to a non-throwing AlertDeliveryResult so one sink failure never blocks others.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is not RequestFailedException { Status: 401 or 403 or 404 })
            {
                Log.DeliveryFailed(_logger, ex);
            }

            return ClassifyFailure(ex);
        }
    }

    internal static bool IsRetryableStatus(int status)
        => status is 0 or 408 or 429 || status >= 500;

    internal static AlertDeliveryResult ClassifyFailure(Exception ex)
        => ex switch
        {
            RequestFailedException { Status: 401 or 403 } => new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "Event Grid authorization failed."
            },
            RequestFailedException { Status: 404 } => new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "Event Grid topic not found."
            },
            RequestFailedException rf => new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = IsRetryableStatus(rf.Status),
                Error = "Event Grid alert delivery failed."
            },
            JsonException or ArgumentException or FormatException or InvalidOperationException => new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "Event Grid alert payload could not be serialized."
            },
            _ => new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = true,
                Error = "Event Grid alert delivery failed."
            }
        };

    private static partial class Log
    {
        [LoggerMessage(10120, LogLevel.Warning, "Event Grid alert delivery failed with an unhandled exception.")]
        public static partial void DeliveryFailed(ILogger logger, Exception ex);
    }
}

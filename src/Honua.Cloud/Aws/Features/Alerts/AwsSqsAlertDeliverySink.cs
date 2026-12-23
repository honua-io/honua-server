// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.SQS;
using Amazon.SQS.Model;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal interface ISqsPublisher
{
    Task<SqsPublishResult> SendMessageAsync(
        string queueUrl,
        string messageBody,
        Dictionary<string, string> attributes,
        CancellationToken cancellationToken);

    Task<AlertSinkSelfCheckResult> ProbeQueueAsync(string queueUrl, CancellationToken cancellationToken)
        => Task.FromResult(new AlertSinkSelfCheckResult(AlertChannelType.AwsSqs, AlertSinkCheckStatus.Healthy, "SQS queue check skipped."));
}

internal sealed record SqsPublishResult(bool Succeeded, bool Retryable, string? Error);

internal sealed class AwsSqsPublisher : ISqsPublisher, IDisposable
{
    private readonly IAmazonSQS _client;

    public AwsSqsPublisher(IAmazonSQS client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public void Dispose() => _client.Dispose();

    public async Task<SqsPublishResult> SendMessageAsync(
        string queueUrl,
        string messageBody,
        Dictionary<string, string> attributes,
        CancellationToken cancellationToken)
    {
        // AWS SDK v4 leaves request collections null (AWSConfigs.InitializeCollections is false), so the
        // attribute map is built here rather than filled through the indexer.
        var request = new SendMessageRequest
        {
            QueueUrl = queueUrl,
            MessageBody = messageBody,
            MessageAttributes = attributes.ToDictionary(
                static pair => pair.Key,
                static pair => new MessageAttributeValue
                {
                    DataType = "String",
                    StringValue = pair.Value
                },
                StringComparer.Ordinal)
        };

        try
        {
            var response = await _client.SendMessageAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.HttpStatusCode is >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices)
            {
                return new SqsPublishResult(true, false, null);
            }

            var retryable = AwsAlertDeliveryHelpers.IsRetryableStatus(response.HttpStatusCode);
            return new SqsPublishResult(false, retryable, $"SQS send responded with {(int)response.HttpStatusCode}.");
        }
        catch (QueueDoesNotExistException)
        {
            return new SqsPublishResult(false, false, "SQS queue not found.");
        }
    }

    public async Task<AlertSinkSelfCheckResult> ProbeQueueAsync(string queueUrl, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.GetQueueAttributesAsync(new GetQueueAttributesRequest
            {
                QueueUrl = queueUrl,
                AttributeNames = ["QueueArn"],
            }, cancellationToken).ConfigureAwait(false);
            return response.HttpStatusCode is >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices
                ? new AlertSinkSelfCheckResult(AlertChannelType.AwsSqs, AlertSinkCheckStatus.Healthy, "SQS queue is reachable.")
                : new AlertSinkSelfCheckResult(AlertChannelType.AwsSqs, AlertSinkCheckStatus.Unreachable, "SQS queue probe returned a non-success status.");
        }
        catch (QueueDoesNotExistException)
        {
            return new AlertSinkSelfCheckResult(AlertChannelType.AwsSqs, AlertSinkCheckStatus.Misconfigured, "Configured SQS queue was not found.");
        }
        catch (Amazon.Runtime.AmazonServiceException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {
            return new AlertSinkSelfCheckResult(AlertChannelType.AwsSqs, AlertSinkCheckStatus.Unauthorized, "SQS queue probe was denied.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AlertSinkSelfCheckResult(AlertChannelType.AwsSqs, AlertSinkCheckStatus.Unreachable, "SQS queue probe failed.");
        }
    }
}

internal sealed partial class AwsSqsAlertDeliverySink : IAlertDeliverySink, IAlertDeliverySelfCheck
{
    private readonly ISqsPublisher _publisher;
    private readonly AlertDeliveryOptions _options;
    private readonly ILogger<AwsSqsAlertDeliverySink> _logger;

    public AwsSqsAlertDeliverySink(
        ISqsPublisher publisher,
        IOptions<AlertDeliveryOptions> options,
        ILogger<AwsSqsAlertDeliverySink> logger)
    {
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public AlertChannelType ChannelType => AlertChannelType.AwsSqs;

    public async Task<AlertSinkSelfCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var queueUrl = _options.Dispatch.AwsSqs?.QueueUrl;
        if (string.IsNullOrWhiteSpace(queueUrl)
            || !Uri.TryCreate(queueUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new AlertSinkSelfCheckResult(
                AlertChannelType.AwsSqs,
                AlertSinkCheckStatus.Misconfigured,
                "AWS SQS queue URL is missing or invalid.");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await _publisher.ProbeQueueAsync(queueUrl, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AlertSinkSelfCheckResult(
                AlertChannelType.AwsSqs,
                AlertSinkCheckStatus.Unreachable,
                "SQS queue probe timed out.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DeliveryFailed(_logger, ex);
            return new AlertSinkSelfCheckResult(
                AlertChannelType.AwsSqs,
                AlertSinkCheckStatus.Unreachable,
                "SQS queue probe failed.");
        }
    }

    public async Task<AlertDeliveryResult> DeliverAsync(
        AlertDispatchItem dispatchItem,
        AlertEventEnvelope alertEvent,
        CancellationToken cancellationToken = default)
    {
        var sqsOptions = _options.Dispatch.AwsSqs;
        if (sqsOptions is null || string.IsNullOrWhiteSpace(sqsOptions.QueueUrl))
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "AWS SQS queue URL is not configured."
            };
        }

        var queueUrl = dispatchItem.Destination ?? sqsOptions.QueueUrl;

        try
        {
            var result = await _publisher.SendMessageAsync(
                queueUrl,
                alertEvent.PayloadJson,
                AlertDeliveryMetadata.BuildStringAttributes(alertEvent),
                cancellationToken).ConfigureAwait(false);

            return new AlertDeliveryResult
            {
                Succeeded = result.Succeeded,
                Retryable = result.Retryable,
                Error = result.Error
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentionally generic: the AWS SDK surfaces a wide range of exception
            // types for transport, throttling, and auth failures. The exception is
            // logged and converted to a non-throwing AlertDeliveryResult so a single
            // sink failure never takes down alert dispatch for other sinks.
            Log.DeliveryFailed(_logger, ex);
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = AwsAlertDeliveryHelpers.IsRetryable(ex),
                Error = "SQS alert delivery failed."
            };
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9051, LogLevel.Warning, "SQS alert delivery failed with an unhandled exception.")]
        public static partial void DeliveryFailed(ILogger logger, Exception ex);
    }
}

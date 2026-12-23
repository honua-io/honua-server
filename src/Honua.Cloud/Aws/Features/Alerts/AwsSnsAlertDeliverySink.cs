// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal interface ISnsPublisher
{
    Task<SnsPublishResult> PublishAsync(SnsMessage message, CancellationToken cancellationToken);

    Task<AlertSinkSelfCheckResult> ProbeTopicAsync(string topicArn, CancellationToken cancellationToken)
        => Task.FromResult(new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Healthy, "SNS topic check skipped."));
}

// MessageStructure "json" makes Message a JSON object holding one body per subscription protocol.
internal sealed record SnsMessage
{
    public required string TopicArn { get; init; }

    public required string Message { get; init; }

    public string? Subject { get; init; }

    public Dictionary<string, string> Attributes { get; init; } = [];

    public string? MessageStructure { get; init; }
}

internal sealed record SnsPublishResult(bool Succeeded, bool Retryable, string? Error);

internal sealed class AwsSnsPublisher : ISnsPublisher, IDisposable
{
    private readonly IAmazonSimpleNotificationService _client;

    public AwsSnsPublisher(IAmazonSimpleNotificationService client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public void Dispose() => _client.Dispose();

    public async Task<SnsPublishResult> PublishAsync(SnsMessage message, CancellationToken cancellationToken)
    {
        // AWS SDK v4 leaves request collections null (AWSConfigs.InitializeCollections is false), so the
        // attribute map is built here rather than filled through the indexer.
        var request = new PublishRequest
        {
            TopicArn = message.TopicArn,
            Message = message.Message,
            Subject = message.Subject,
            MessageStructure = message.MessageStructure,
            MessageAttributes = message.Attributes.ToDictionary(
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
            var response = await _client.PublishAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.HttpStatusCode is >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices)
            {
                return new SnsPublishResult(true, false, null);
            }

            var retryable = AwsAlertDeliveryHelpers.IsRetryableStatus(response.HttpStatusCode);
            return new SnsPublishResult(false, retryable, $"SNS publish responded with {(int)response.HttpStatusCode}.");
        }
        catch (AuthorizationErrorException)
        {
            return new SnsPublishResult(false, false, "SNS authorization failed.");
        }
        catch (NotFoundException)
        {
            return new SnsPublishResult(false, false, "SNS topic not found.");
        }
    }

    public async Task<AlertSinkSelfCheckResult> ProbeTopicAsync(string topicArn, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.GetTopicAttributesAsync(new GetTopicAttributesRequest { TopicArn = topicArn }, cancellationToken)
                .ConfigureAwait(false);
            return response.HttpStatusCode is >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices
                ? new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Healthy, "SNS topic is reachable.")
                : new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Unreachable, "SNS topic probe returned a non-success status.");
        }
        catch (AuthorizationErrorException)
        {
            return new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Unauthorized, "SNS topic probe was denied.");
        }
        catch (NotFoundException)
        {
            return new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Misconfigured, "Configured SNS topic was not found.");
        }
        catch (InvalidParameterException)
        {
            return new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Misconfigured, "Configured SNS topic ARN is invalid.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Unreachable, "SNS topic probe failed.");
        }
    }
}

internal sealed partial class AwsSnsAlertDeliverySink : IAlertDeliverySink, IAlertDeliverySelfCheck
{
    private readonly ISnsPublisher _publisher;
    private readonly AlertDeliveryOptions _options;
    private readonly ILogger<AwsSnsAlertDeliverySink> _logger;

    public AwsSnsAlertDeliverySink(
        ISnsPublisher publisher,
        IOptions<AlertDeliveryOptions> options,
        ILogger<AwsSnsAlertDeliverySink> logger)
    {
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public AlertChannelType ChannelType => AlertChannelType.AwsSns;

    public async Task<AlertSinkSelfCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var topicArn = _options.Dispatch.AwsSns?.TopicArn;
        if (string.IsNullOrWhiteSpace(topicArn) || !topicArn.StartsWith("arn:aws", StringComparison.Ordinal))
        {
            return new AlertSinkSelfCheckResult(
                AlertChannelType.AwsSns,
                AlertSinkCheckStatus.Misconfigured,
                "AWS SNS topic ARN is missing or invalid.");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await _publisher.ProbeTopicAsync(topicArn, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AlertSinkSelfCheckResult(
                AlertChannelType.AwsSns,
                AlertSinkCheckStatus.Unreachable,
                "SNS topic probe timed out.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DeliveryFailed(_logger, ex);
            return new AlertSinkSelfCheckResult(
                AlertChannelType.AwsSns,
                AlertSinkCheckStatus.Unreachable,
                "SNS topic probe failed.");
        }
    }

    public async Task<AlertDeliveryResult> DeliverAsync(
        AlertDispatchItem dispatchItem,
        AlertEventEnvelope alertEvent,
        CancellationToken cancellationToken = default)
    {
        var snsOptions = _options.Dispatch.AwsSns;
        if (snsOptions is null || string.IsNullOrWhiteSpace(snsOptions.TopicArn))
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "AWS SNS topic ARN is not configured."
            };
        }

        var topicArn = dispatchItem.Destination ?? snsOptions.TopicArn;

        try
        {
            var result = await _publisher.PublishAsync(SnsAlertMessage.Build(topicArn, alertEvent), cancellationToken)
                .ConfigureAwait(false);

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
                Error = "SNS alert delivery failed."
            };
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9050, LogLevel.Warning, "SNS alert delivery failed with an unhandled exception.")]
        public static partial void DeliveryFailed(ILogger logger, Exception ex);
    }
}

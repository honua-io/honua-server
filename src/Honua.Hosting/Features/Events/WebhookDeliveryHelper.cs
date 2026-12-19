// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.Infrastructure.Events;

internal static partial class WebhookDeliveryHelper
{
    // A slow webhook consumer must not absorb every outbound socket; 64 covers burst delivery.
    private const int MaxConnectionsPerWebhookHost = 64;

    private static readonly PinnedDnsFailureMessages PinnedConnectionFailures = new(
        FeatureChangeWebhookUrlValidation.DisallowedAddressMessage,
        "Unable to establish a secure connection to the webhook host.");

    internal static PinnedDnsHandlerOptions PinnedDnsOptions { get; } = new()
    {
        Messages = PinnedConnectionFailures,
        MaxConnectionsPerServer = MaxConnectionsPerWebhookHost,
    };

    internal static string ComputeSignature(string secret, string timestamp, string payload)
        => WebhookSignatureHelper.ComputeSignature(secret, timestamp, payload);

    // Rejected means the receiver refused this payload (400, 409, 413, 422 or another 4xx), which a resend
    // cannot change. A refusal of the endpoint itself (401, 403, 404, 405, 410) usually means the receiver
    // is mid-rotation or redeploy, so it is Failed like a 5xx, 408, 429, a redirect (never followed) or a
    // transport error: the caller keeps the event and tries again later.
    internal static async Task<WebhookDeliveryOutcome> DeliverWithRetryAsync(
        WebhookDeliveryRequest request,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var timestamp = request.Timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = ComputeSignature(request.Secret, timestamp, request.Payload);
        var maxAttempts = Math.Max(1, request.MaxAttempts);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, request.RequestTimeoutSeconds)));

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, request.WebhookUri)
                {
                    Content = new StringContent(request.Payload, Encoding.UTF8, "application/json")
                };
                AddValidatedHeader(httpRequest.Headers, "X-Honua-Event-Id", request.EventId);
                AddValidatedHeader(httpRequest.Headers, "X-Honua-Event-Timestamp", timestamp);
                AddValidatedHeader(httpRequest.Headers, "X-Honua-Signature", $"sha256={signature}");
                AddValidatedHeader(httpRequest.Headers, "Idempotency-Key", request.EventId);

                var client = httpClientFactory.CreateClient(request.HttpClientName);
                using var response = await client.SendAsync(httpRequest, timeoutCts.Token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    LogDeliverySucceeded(logger, request.EventId, response.StatusCode);
                    return WebhookDeliveryOutcome.Delivered;
                }

                var status = (int)response.StatusCode;
                var isRetryable = status >= 500 || status is 408 or 429;
                LogDeliveryFailed(logger, request.EventId, attempt, status, isRetryable);
                if (!isRetryable)
                {
                    return status is >= 400 and < 500 && !IsEndpointRefusal(status)
                        ? WebhookDeliveryOutcome.Rejected
                        : WebhookDeliveryOutcome.Failed;
                }

                if (attempt == maxAttempts)
                {
                    return WebhookDeliveryOutcome.Failed;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // Intentional: this is one attempt within the retry loop below — transport
            // failures (DNS, TLS, connection reset) must be caught so the loop can retry
            // with backoff rather than fail the whole delivery on a transient error.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogDeliveryException(logger, request.EventId, attempt, ex);
                if (attempt == maxAttempts)
                {
                    return WebhookDeliveryOutcome.Failed;
                }
            }

            var delayMs = ComputeBackoffDelayMilliseconds(request, attempt);
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken).ConfigureAwait(false);
        }

        return WebhookDeliveryOutcome.Failed;
    }

    internal static bool IsEndpointRefusal(int status)
        => status is 401 or 403 or 404 or 405 or 410;

    internal static int ComputeBackoffDelayMilliseconds(WebhookDeliveryRequest request, int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        var initialBackoff = Math.Max(1, request.InitialBackoffMs);
        var maxBackoff = Math.Max(1, request.MaxBackoffMs);
        var shift = attempt - 1;
        var exponentialDelay = shift >= 31 || initialBackoff > (maxBackoff >> shift)
            ? maxBackoff
            : (long)initialBackoff << shift;

        if (exponentialDelay <= 1)
        {
            return 1;
        }

        // Apply deterministic per-event jitter so concurrent retries do not herd while
        // preserving reproducible behavior in tests and diagnostics.
        var hash = ComputeDeterministicHash(request.EventId);
        hash = unchecked((hash * 16777619u) ^ (uint)attempt);
        var jitterPercent = (int)(hash % 21u) - 10; // [-10%, +10%]
        var jitteredDelay = exponentialDelay + ((exponentialDelay * jitterPercent) / 100L);

        return (int)Math.Clamp(jitteredDelay, 1L, maxBackoff);
    }

    internal static void AddValidatedHeader(HttpHeaders headers, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);

        var sanitizedValue = SanitizeHeaderValue(value);

        try
        {
            headers.Add(name, sanitizedValue);
        }
        catch (FormatException)
        {
            headers.Add(name, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))));
        }
    }

    internal static string SanitizeHeaderValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var sanitized = new string(value
            .Where(character => (character >= 0x20 && character != 0x7f) || character == '\t')
            .ToArray());

        return sanitized.Length > 0
            ? sanitized
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static uint ComputeDeterministicHash(string value)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var character in value)
            {
                hash ^= character;
                hash *= 16777619u;
            }

            return hash;
        }
    }

    [LoggerMessage(EventId = 9001, Level = LogLevel.Debug, Message = "Webhook delivery succeeded for event {FeatureEventId} with status {StatusCode}.")]
    private static partial void LogDeliverySucceeded(ILogger logger, string featureEventId, System.Net.HttpStatusCode statusCode);

    [LoggerMessage(EventId = 9002, Level = LogLevel.Warning, Message = "Webhook delivery failed for event {FeatureEventId} on attempt {Attempt} with status {StatusCode}. Retryable={Retryable}.")]
    private static partial void LogDeliveryFailed(ILogger logger, string featureEventId, int attempt, int statusCode, bool retryable);

    [LoggerMessage(EventId = 9003, Level = LogLevel.Warning, Message = "Webhook delivery threw for event {FeatureEventId} on attempt {Attempt}.")]
    private static partial void LogDeliveryException(ILogger logger, string featureEventId, int attempt, Exception exception);
}

internal enum WebhookDeliveryOutcome
{
    Delivered,
    Rejected,
    Failed
}

internal readonly record struct WebhookDeliveryRequest
{
    public required string Payload { get; init; }

    public required string EventId { get; init; }

    public required DateTimeOffset Timestamp { get; init; }

    public required Uri WebhookUri { get; init; }

    public required string Secret { get; init; }

    public required string HttpClientName { get; init; }

    public required int MaxAttempts { get; init; }

    public required int InitialBackoffMs { get; init; }

    public required int MaxBackoffMs { get; init; }

    public required int RequestTimeoutSeconds { get; init; }
}

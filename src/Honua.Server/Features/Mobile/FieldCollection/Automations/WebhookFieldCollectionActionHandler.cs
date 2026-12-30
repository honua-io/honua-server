// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Mobile.FieldCollection.Abstractions;
using Honua.Core.Features.Mobile.FieldCollection.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Events;
using Honua.Server.Features.Infrastructure.Configuration;

namespace Honua.Server.Features.Mobile.FieldCollection.Automations;

internal sealed class WebhookFieldCollectionActionHandler : IFieldCollectionActionHandler
{
    internal const string HttpClientName = "fieldcollection-automation-webhook";
    internal const string UrlKey = "url";
    internal const string SecretKey = "secret";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISecretProvider? _secretProvider;

    public WebhookFieldCollectionActionHandler(
        IHttpClientFactory httpClientFactory,
        ISecretProvider? secretProvider = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _secretProvider = secretProvider;
    }

    public FieldCollectionAutomationActionType ActionType => FieldCollectionAutomationActionType.Webhook;

    public async Task<FieldCollectionActionResult> ExecuteAsync(
        FieldCollectionActionInvocation invocation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        var configuration = invocation.Action.Configuration;
        if (!configuration.TryGetValue(UrlKey, out var url) || string.IsNullOrWhiteSpace(url))
        {
            return FieldCollectionActionResult.Failure("Webhook 'url' is not configured.", retryable: false);
        }

        if (!configuration.TryGetValue(SecretKey, out var configuredSecret) || string.IsNullOrWhiteSpace(configuredSecret))
        {
            return FieldCollectionActionResult.Failure("Webhook signing 'secret' is not configured.", retryable: false);
        }

        var secretResolution = await ResolveSigningSecretAsync(configuredSecret, cancellationToken).ConfigureAwait(false);
        if (secretResolution.Failure is { } secretFailure)
        {
            return secretFailure;
        }

        var secret = secretResolution.Value!;

        var validation = await OutboundHttpUrlValidator
            .ValidateAsync(url, cancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid || validation.Uri is null)
        {
            return FieldCollectionActionResult.Failure(
                $"Webhook destination {validation.ErrorMessage ?? "must be a valid HTTPS URL."}",
                retryable: false);
        }

        var payload = TryBuildPayload(invocation.Event);
        if (payload is null)
        {
            return FieldCollectionActionResult.Failure("Webhook feature payload is not valid JSON.", retryable: false);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, validation.Uri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };

            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var signature = WebhookDeliveryHelper.ComputeSignature(secret, timestamp, payload);
            WebhookDeliveryHelper.AddValidatedHeader(request.Headers, "X-Honua-FieldCollection-Action", invocation.Action.Id);
            WebhookDeliveryHelper.AddValidatedHeader(request.Headers, "X-Honua-Event-Timestamp", timestamp);
            WebhookDeliveryHelper.AddValidatedHeader(request.Headers, "X-Honua-Signature", $"sha256={signature}");
            WebhookDeliveryHelper.AddValidatedHeader(request.Headers, "Idempotency-Key", invocation.InvocationId);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return FieldCollectionActionResult.Success();
            }

            var retryable = (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests;
            return FieldCollectionActionResult.Failure(
                $"Webhook responded with {(int)response.StatusCode}.",
                retryable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentional catch-all: this is a single automation webhook delivery
        // attempt; any transport/serialization failure is reported as a
        // retryable action failure rather than propagating out of the handler.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FieldCollectionActionResult.Failure(
                ex is HttpRequestException ? "Webhook delivery failed." : "Webhook delivery could not be completed.",
                retryable: true);
        }
    }

    private async Task<SigningSecretResolution> ResolveSigningSecretAsync(
        string configuredSecret,
        CancellationToken cancellationToken)
    {
        if (!SecretReferenceResolutionHelper.IsSecretReference(configuredSecret, _secretProvider))
        {
            return new SigningSecretResolution(configuredSecret, null);
        }

        var resolved = await SecretReferenceResolutionHelper
            .ResolveAsync(configuredSecret, new(_secretProvider, "FieldCollection:Webhook:Secret"), cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            var retryable = _secretProvider?.IsSecretReference(configuredSecret) == true;
            return new SigningSecretResolution(
                null,
                FieldCollectionActionResult.Failure("Webhook signing secret could not be resolved.", retryable));
        }

        return new SigningSecretResolution(resolved, null);
    }

    private readonly record struct SigningSecretResolution(string? Value, FieldCollectionActionResult? Failure);

    private static string? TryBuildPayload(FieldCollectionAutomationEvent automationEvent)
    {
        try
        {
            return BuildPayload(automationEvent);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string BuildPayload(FieldCollectionAutomationEvent automationEvent)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("changeId", automationEvent.ChangeId);
            writer.WriteString("clientId", automationEvent.ClientId);
            writer.WriteString("featureId", automationEvent.FeatureId);
            writer.WriteNumber("layerId", automationEvent.LayerId);
            writer.WriteString("operation", OperationToWire(automationEvent.Operation));
            writer.WriteNumber("version", automationEvent.Version);
            writer.WriteNumber("generation", automationEvent.Generation);
            writer.WriteString("timestamp", automationEvent.Timestamp);

            if (automationEvent.FeaturePayloadJson is { Length: > 0 } featureJson)
            {
                writer.WritePropertyName("feature");
                using var document = JsonDocument.Parse(featureJson);
                document.RootElement.WriteTo(writer);
            }
            else
            {
                writer.WriteNull("feature");
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string OperationToWire(FieldCollectionChangeOperation operation) => operation switch
    {
        FieldCollectionChangeOperation.Insert => "insert",
        FieldCollectionChangeOperation.Update => "update",
        FieldCollectionChangeOperation.Delete => "delete",
        _ => "update",
    };
}

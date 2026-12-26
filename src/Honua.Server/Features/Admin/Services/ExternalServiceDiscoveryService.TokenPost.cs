// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin.Services;

internal sealed partial class ExternalServiceDiscoveryService
{
    private const int TokenEndpointMaxRetries = 2;

    private static bool IsTransientTokenStatus(int? statusCode)
        => statusCode is >= 500 or 429;

    private readonly record struct TokenPostRequest(
        Uri TokenUri,
        IReadOnlyCollection<KeyValuePair<string, string>> Form,
        int TimeoutSeconds);

    private readonly record struct FormPostSpec<T>(
        Uri Uri,
        IReadOnlyList<KeyValuePair<string, string>> FormItems,
        JsonTypeInfo<T> JsonTypeInfo);

    private readonly record struct FormPostAttempt(int TimeoutSeconds, CancellationToken CancellationToken);

    private readonly record struct FormPostOutcome<T>(T? Value, string? FailureMessage)
    {
        public static FormPostOutcome<T> Succeeded(T value) => new(value, null);

        public static FormPostOutcome<T> RetryableFailure(string message) => new(default, message);
    }

    private async Task<GeoServicesTokenDocument> PostTokenWithRetryAsync(
        TokenPostRequest request,
        CancellationToken cancellationToken)
    {
        var spec = new FormPostSpec<GeoServicesTokenDocument>(
            request.TokenUri,
            request.Form.ToArray(),
            ExternalServiceDiscoveryJsonContext.Default.GeoServicesTokenDocument);
        var attemptOptions = new FormPostAttempt(Math.Max(1, request.TimeoutSeconds), cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            var token = await PostFormAsync(spec, attemptOptions).ConfigureAwait(false);
            if (!IsTransientTokenStatus(token.Error?.Code) || attempt >= TokenEndpointMaxRetries)
            {
                return token;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<T> PostFormAsync<T>(
        FormPostSpec<T> request,
        FormPostAttempt attemptOptions)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);

        for (var attempt = 0; ; attempt++)
        {
            var outcome = await SendFormAttemptAsync(client, request, attemptOptions).ConfigureAwait(false);
            if (outcome.FailureMessage is null)
            {
                return outcome.Value!;
            }

            if (attempt < TokenEndpointMaxRetries)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), attemptOptions.CancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            throw new ExternalServiceDiscoveryRemoteException(outcome.FailureMessage);
        }
    }

    private async Task<FormPostOutcome<T>> SendFormAttemptAsync<T>(
        HttpClient client,
        FormPostSpec<T> spec,
        FormPostAttempt attempt)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(attempt.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(attempt.TimeoutSeconds));

        using var content = new FormUrlEncodedContent(spec.FormItems);
        using var requestMessage = new HttpRequestMessage(HttpMethod.Post, spec.Uri) { Content = content };
        HttpResponseMessage response;
        try
        {
            response = await client
                .SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            && !attempt.CancellationToken.IsCancellationRequested)
        {
            return FormPostOutcome<T>.RetryableFailure("Authentication token endpoint could not be reached.");
        }

        using (response)
        {
            return await ReadFormResponseAsync(response, spec.JsonTypeInfo, timeoutCts.Token).ConfigureAwait(false);
        }
    }

    private static async Task<FormPostOutcome<T>> ReadFormResponseAsync<T>(
        HttpResponseMessage response,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken timeoutToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var statusCode = (int)response.StatusCode;
            return IsTransientTokenStatus(statusCode)
                ? FormPostOutcome<T>.RetryableFailure(
                    $"Authentication token endpoint is temporarily unavailable (status {statusCode}).")
                : throw new ExternalServiceDiscoveryRequestException(
                    $"Authentication token endpoint returned status {statusCode}.");
        }

        using var buffered = await ReadBoundedContentAsync(response.Content, timeoutToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize(buffered, jsonTypeInfo)
            ?? throw new ExternalServiceDiscoveryRemoteException("Authentication token endpoint returned an empty response.");
        return FormPostOutcome<T>.Succeeded(result);
    }
}

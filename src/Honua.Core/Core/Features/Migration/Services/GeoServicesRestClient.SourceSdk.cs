// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Domain;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Polly;

namespace Honua.Core.Features.Migration.Services;

// The server keeps the outbound guard, pinned DNS, credentials, timeouts, and retries, and no secret is placed in the request URL.
internal sealed partial class GeoServicesRestClient
{
    private const string DefaultSdkEnvelopeMessage = "GeoServices returned an error.";

    // The outer client policy owns retry count, per-attempt timeout, and Retry-After; the HTTP handler keeps only the circuit breaker.
    internal static ResiliencePolicyOptions HttpHandlerResilienceOptions { get; } =
        HttpResiliencePolicies.SlowServiceDefaults with { MaxRetryAttempts = 0 };

    internal Task<JsonDocument> GetServiceMetadataAsync(
        string serviceUrl,
        int maxRetries,
        int timeoutSeconds,
        GeoservicesCredentialDescriptor? credentials,
        CancellationToken cancellationToken)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        return ExecuteSourceRequestAsync(
            normalizedUrl, $"{normalizedUrl}?f=json", timeoutSeconds, maxRetries, credentials,
            static (client, serviceId, ct) => client.GetServiceMetadataAsync(serviceId, ct), cancellationToken);
    }

    internal Task<JsonDocument> GetLayerMetadataAsync(
        string serviceUrl,
        int layerId,
        int maxRetries,
        int timeoutSeconds,
        GeoservicesCredentialDescriptor? credentials,
        CancellationToken cancellationToken)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        return ExecuteSourceRequestAsync(
            normalizedUrl, $"{normalizedUrl}/{layerId}?f=json", timeoutSeconds, maxRetries, credentials,
            (client, serviceId, ct) => client.GetLayerMetadataAsync(serviceId, layerId, ct), cancellationToken);
    }

    private Task<T> ExecuteSourceRequestAsync<T>(
        string normalizedUrl,
        string resourceUrl,
        int timeoutSeconds,
        int maxRetries,
        GeoservicesCredentialDescriptor? credentials,
        Func<HonuaFeatureServerClient, string, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
        => ExecuteWithMintedTokenEvictionAsync(
            new TokenMintTarget(normalizedUrl, timeoutSeconds, maxRetries) { Credentials = credentials },
            async (effectiveCredentials, ct) =>
            {
                using var sourceHttpClient = CreateSourceHttpClient(effectiveCredentials);
                return await ExecuteSourceRequestAsync(
                    sourceHttpClient,
                    normalizedUrl,
                    resourceUrl,
                    timeoutSeconds,
                    maxRetries,
                    effectiveCredentials,
                    operation,
                    ct).ConfigureAwait(false);
            },
            cancellationToken);

    private enum MintedTokenSource
    {
        None,
        Cached,
        Fresh
    }

    private readonly record struct TokenMintTarget(
        string NormalizedServiceUrl,
        int TimeoutSeconds,
        int MaxRetries)
    {
        public GeoservicesCredentialDescriptor? Credentials { get; init; }
    }

    private readonly record struct PreparedCredentials
    {
        public GeoservicesCredentialDescriptor? Effective { get; init; }
        public string? CacheKey { get; init; }
        public CachedGeoServicesToken? CachedToken { get; init; }
        public MintedTokenSource Source { get; init; }
    }

    private readonly record struct TokenMintRequest(
        string TokenUrl,
        int TimeoutSeconds,
        GeoservicesCredentialDescriptor Credentials);

    private readonly record struct CachedGeoServicesToken(string Token, DateTimeOffset ExpiresAt);

    private async Task<T> ExecuteWithMintedTokenEvictionAsync<T>(
        TokenMintTarget target,
        Func<GeoservicesCredentialDescriptor?, CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken)
    {
        var prepared = await PrepareCredentialsWithCacheInfoAsync(target, target.Credentials, cancellationToken).ConfigureAwait(false);
        try
        {
            return await execute(prepared.Effective, cancellationToken).ConfigureAwait(false);
        }
        catch (GeoServicesAuthenticationException ex) when (ShouldEvictMintedToken(prepared, ex))
        {
            EvictMintedToken(prepared);
            if (!ShouldRetryAfterTokenEviction(prepared, ex))
            {
                throw;
            }

            return await RetryWithRefreshedTokenAsync(target, execute, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<T> RetryWithRefreshedTokenAsync<T>(
        TokenMintTarget target,
        Func<GeoservicesCredentialDescriptor?, CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken)
    {
        var refreshed = await PrepareCredentialsWithCacheInfoAsync(target, target.Credentials, cancellationToken).ConfigureAwait(false);
        try
        {
            return await execute(refreshed.Effective, cancellationToken).ConfigureAwait(false);
        }
        catch (GeoServicesAuthenticationException ex) when (ShouldEvictMintedToken(refreshed, ex))
        {
            EvictMintedToken(refreshed);
            throw;
        }
    }

    private static bool ShouldEvictMintedToken(PreparedCredentials prepared, GeoServicesAuthenticationException exception)
        => prepared.CacheKey is not null && exception.UpstreamStatusCode is 498 or 401 or 403;

    private static bool ShouldRetryAfterTokenEviction(PreparedCredentials prepared, GeoServicesAuthenticationException exception)
        => prepared.Source == MintedTokenSource.Cached && exception.UpstreamStatusCode is 498 or 401;

    private void EvictMintedToken(PreparedCredentials prepared)
    {
        if (prepared.CacheKey is not null && prepared.CachedToken is { } token)
        {
            _mintedTokens.TryRemove(new KeyValuePair<string, CachedGeoServicesToken>(prepared.CacheKey, token));
        }
    }

    private Exception EvictIfAuthenticationFailure(
        Exception exception,
        GeoservicesCredentialDescriptor? credentials)
    {
        if (exception is GeoServicesAuthenticationException authEx)
        {
            EvictMatchingMintedToken(credentials, authEx);
        }

        return exception;
    }

    private void EvictMatchingMintedToken(GeoservicesCredentialDescriptor? credentials, GeoServicesAuthenticationException exception)
    {
        if (exception.UpstreamStatusCode is not (498 or 401 or 403) ||
            string.IsNullOrWhiteSpace(credentials?.AccessToken))
        {
            return;
        }

        foreach (var entry in _mintedTokens)
        {
            if (string.Equals(entry.Value.Token, credentials.AccessToken, StringComparison.Ordinal))
            {
                _mintedTokens.TryRemove(entry);
            }
        }
    }

    private async Task<GeoservicesCredentialDescriptor?> PrepareCredentialsAsync(
        TokenMintTarget target,
        GeoservicesCredentialDescriptor? credentials,
        CancellationToken cancellationToken)
        => (await PrepareCredentialsWithCacheInfoAsync(target, credentials, cancellationToken).ConfigureAwait(false)).Effective;

    private async Task<PreparedCredentials> PrepareCredentialsWithCacheInfoAsync(
        TokenMintTarget target,
        GeoservicesCredentialDescriptor? credentials,
        CancellationToken cancellationToken)
    {
        if (credentials is null ||
            credentials.GetNormalizedMode() != GeoservicesAuthenticationModes.GeneratedToken ||
            !string.IsNullOrWhiteSpace(credentials.AccessToken))
        {
            return new PreparedCredentials { Effective = credentials, Source = MintedTokenSource.None };
        }

        ValidateTokenMintCredentials(credentials);
        var tokenUrl = ResolveGeoServicesTokenUrl(target.NormalizedServiceUrl, credentials.TokenUrl);
        await EnsureSafeOutboundUriAsync(tokenUrl, cancellationToken).ConfigureAwait(false);

        var cacheKey = ComputeTokenCacheKey(tokenUrl, credentials);
        var now = DateTimeOffset.UtcNow;
        if (_mintedTokens.TryGetValue(cacheKey, out var cached) && now < cached.ExpiresAt)
        {
            return new PreparedCredentials
            {
                Effective = WithMintedToken(credentials, cached.Token),
                CacheKey = cacheKey,
                CachedToken = cached,
                Source = MintedTokenSource.Cached
            };
        }

        return await MintAndCacheTokenAsync(target, new TokenMintRequest(tokenUrl, target.TimeoutSeconds, credentials), cancellationToken)
            .ConfigureAwait(false);
    }

    private static void ValidateTokenMintCredentials(GeoservicesCredentialDescriptor credentials)
    {
        if (string.IsNullOrWhiteSpace(credentials.Username) || string.IsNullOrWhiteSpace(credentials.Password))
        {
            throw new GeoServicesAuthenticationException(
                GeoServicesAuthenticationFailureKind.CredentialRequired,
                401,
                "ArcGIS token authentication requires a username and password.");
        }
    }

    private async Task<PreparedCredentials> MintAndCacheTokenAsync(
        TokenMintTarget target,
        TokenMintRequest mintRequest,
        CancellationToken cancellationToken)
    {
        var policy = CreateSourceRequestPolicy<CachedGeoServicesToken>(
            BuildHttpOptions(target.MaxRetries), target.MaxRetries, cancellationToken);
        var minted = await policy
            .ExecuteAsync(ct => MintGeoServicesTokenAsync(mintRequest, ct), cancellationToken)
            .ConfigureAwait(false);
        var cacheKey = ComputeTokenCacheKey(mintRequest.TokenUrl, mintRequest.Credentials);
        StoreMintedToken(cacheKey, minted, DateTimeOffset.UtcNow);
        return new PreparedCredentials
        {
            Effective = WithMintedToken(mintRequest.Credentials, minted.Token),
            CacheKey = cacheKey,
            CachedToken = minted,
            Source = MintedTokenSource.Fresh
        };
    }

    private static GeoservicesCredentialDescriptor WithMintedToken(
        GeoservicesCredentialDescriptor credentials,
        string token)
        => credentials with
        {
            Mode = GeoservicesAuthenticationModes.Token,
            AccessToken = token,
            Password = null
        };

    private async Task<CachedGeoServicesToken> MintGeoServicesTokenAsync(
        TokenMintRequest mintRequest,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, mintRequest.TimeoutSeconds)));
        using var request = new HttpRequestMessage(HttpMethod.Post, mintRequest.TokenUrl)
        {
            Content = new FormUrlEncodedContent(BuildGenerateTokenForm(mintRequest.Credentials))
        };
        EnsureSecretPermittedFor(request, mintRequest.Credentials);
        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);
        var redactedUrl = RedactGeoServicesTokenParameters(mintRequest.TokenUrl);
        if (!response.IsSuccessStatusCode)
        {
            throw CreateTokenRequestFailure(response.StatusCode, redactedUrl);
        }

        var payload = await MigrationHttpContentReader.ReadStringWithLimitAsync(
            response,
            MigrationHttpContentReader.DefaultMaxResponseBytes,
            timeoutCts.Token).ConfigureAwait(false);
        return ParseMintedTokenResponse(payload, redactedUrl);
    }

    // An error in the body with no code still refuses the request.
    private const int StatusCodeOfUnspecifiedRefusal = 400;

    private static HttpRequestException CreateTokenRequestFailure(HttpStatusCode status, string redactedUrl)
    {
        var statusCode = (int)status;
        var message = $"ArcGIS token request failed (status {statusCode}) for '{redactedUrl}'.";
        return statusCode is 400 or 401 or 403 or 498 or 499
            ? new GeoServicesAuthenticationException(
                GeoServicesAuthenticationFailureKind.CredentialDenied, statusCode, message)
            : new HttpRequestException(message, inner: null, status);
    }

    private static List<KeyValuePair<string, string>> BuildGenerateTokenForm(GeoservicesCredentialDescriptor credentials)
    {
        var form = new List<KeyValuePair<string, string>>(capacity: 6)
        {
            new("username", credentials.Username!),
            new("password", credentials.Password!),
            new("f", "json"),
            new("expiration", "60")
        };
        if (!string.IsNullOrWhiteSpace(credentials.Referer))
        {
            form.Add(new("referer", credentials.Referer.Trim()));
            form.Add(new("client", "referer"));
        }
        else
        {
            form.Add(new("client", "requestip"));
        }

        return form;
    }

    private static CachedGeoServicesToken ParseMintedTokenResponse(string payload, string redactedUrl)
    {
        GeoServicesGenerateTokenResponse? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(payload, GeoServicesJsonContext.Default.GeoServicesGenerateTokenResponse);
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException($"ArcGIS token endpoint returned an invalid response for '{redactedUrl}'.", ex);
        }

        if (parsed?.Error is { } error)
        {
            throw CreateTokenRequestFailure((HttpStatusCode)(error.Code is > 0 ? error.Code : StatusCodeOfUnspecifiedRefusal), redactedUrl);
        }

        if (string.IsNullOrWhiteSpace(parsed?.Token))
        {
            throw new HttpRequestException($"ArcGIS token endpoint returned no token for '{redactedUrl}'.");
        }

        var now = DateTimeOffset.UtcNow;
        var maxExpiry = now.AddMinutes(50);
        var expiresAt = parsed.Expires is { } expires
            && expires is > 0 and <= ExactAttributeValues.MaxUtcEpochMilliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds(expires).AddMinutes(-2)
            : now.AddMinutes(45);
        return new CachedGeoServicesToken(parsed.Token.Trim(), expiresAt > maxExpiry ? maxExpiry : expiresAt);
    }

    internal static GeoservicesEditFieldsInfo? ParseEditFieldsInfo(IDictionary<string, JsonElement>? additionalProperties)
    {
        if (additionalProperties is null || additionalProperties.Count == 0)
        {
            return null;
        }

        JsonElement editFieldsElement = default;
        var found = false;
        foreach (var pair in additionalProperties)
        {
            if (string.Equals(pair.Key, "editFieldsInfo", StringComparison.OrdinalIgnoreCase))
            {
                editFieldsElement = pair.Value;
                found = true;
                break;
            }
        }

        if (!found || editFieldsElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var info = new GeoservicesEditFieldsInfo
        {
            CreatorField = GetOptionalTrimmedString(editFieldsElement, "creatorField"),
            CreationDateField = GetOptionalTrimmedString(editFieldsElement, "creationDateField"),
            EditorField = GetOptionalTrimmedString(editFieldsElement, "editorField"),
            EditDateField = GetOptionalTrimmedString(editFieldsElement, "editDateField")
        };
        return info.HasAny ? info : null;
    }

    private static string? GetOptionalTrimmedString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var trimmed = value.GetString()?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private void StoreMintedToken(string cacheKey, CachedGeoServicesToken token, DateTimeOffset now)
    {
        if (_mintedTokens.Count >= 64)
        {
            foreach (var entry in _mintedTokens)
            {
                if (now >= entry.Value.ExpiresAt)
                {
                    _mintedTokens.TryRemove(entry.Key, out _);
                }
            }

            if (_mintedTokens.Count >= 64)
            {
                _mintedTokens.Clear();
            }
        }

        _mintedTokens[cacheKey] = token;
    }

    internal static string ResolveGeoServicesTokenUrl(string normalizedServiceUrl, string? configuredTokenUrl)
    {
        if (!string.IsNullOrWhiteSpace(configuredTokenUrl))
        {
            return configuredTokenUrl.Trim();
        }

        if (!Uri.TryCreate(normalizedServiceUrl, UriKind.Absolute, out var serviceUri))
        {
            throw new HttpRequestException("ArcGIS service URL must be a valid HTTPS URL.");
        }

        var segments = serviceUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var instance = segments.Length > 0 ? segments[0] : "arcgis";
        return $"{serviceUri.GetLeftPart(UriPartial.Authority)}/{instance}/tokens/generateToken";
    }

    private static string ComputeTokenCacheKey(string tokenUrl, GeoservicesCredentialDescriptor credentials)
    {
        var material = $"{tokenUrl}\n{credentials.Username}\n{credentials.Referer?.Trim() ?? string.Empty}\n{credentials.Password}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(material);
        try
        {
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<T> ExecuteSourceRequestAsync<T>(
        HttpClient sourceHttpClient,
        string normalizedUrl,
        string resourceUrl,
        int timeoutSeconds,
        int maxRetries,
        GeoservicesCredentialDescriptor? credentials,
        Func<HonuaFeatureServerClient, string, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await EnsureSafeOutboundUriAsync(normalizedUrl, cancellationToken).ConfigureAwait(false);

        if (!ArcGisServiceRoot.TryParse(new Uri(normalizedUrl, UriKind.Absolute), out var serviceRoot))
        {
            throw new HttpRequestException(InvalidServiceRootUrlMessage);
        }

        var client = new HonuaFeatureServerClient(
            sourceHttpClient,
            serviceRoot.ToClientOptions(MigrationHttpContentReader.DefaultMaxResponseBytes));
        var options = BuildHttpOptions(maxRetries);
        var policy = CreateSourceRequestPolicy<T>(options, maxRetries, cancellationToken);

        try
        {
            return await policy.ExecuteAsync(
                async ct =>
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                    return await operation(client, serviceRoot.ServiceId, timeoutCts.Token).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (TranslateSourceException(ex, resourceUrl, credentials) is { } translated)
        {
            throw translated;
        }
    }

    // Credentials are applied as headers on the pinned-DNS client, so no secret is placed in the request URL.
    private HttpClient CreateSourceHttpClient(GeoservicesCredentialDescriptor? credentials)
        => new(new SourceTransportHandler(_httpClient, credentials), disposeHandler: true)
        {
            // The injected client enforces its own timeout; per-attempt timeouts are applied above.
            Timeout = Timeout.InfiniteTimeSpan
        };

    private IAsyncPolicy<T> CreateSourceRequestPolicy<T>(
        ResiliencePolicyOptions options,
        int maxRetries,
        CancellationToken cancellationToken)
    {
        var builder = Policy<T>
            .Handle<HttpRequestException>(IsRetryableRequestFailure)
            .Or<HonuaFeatureServerException>(IsRetryableTransportFailure)
            .Or<OperationCanceledException>(_ => !cancellationToken.IsCancellationRequested);

        return ResiliencePolicyFactory.CreateStandardPolicy(
            builder,
            options,
            onRetry: (result, delay, attempt) =>
                Log.RetryingRequest(_logger, attempt, maxRetries, delay.TotalSeconds, GetSourceFailureMessage(result.Exception)),
            retryDelayProvider: (attempt, result, _) =>
            {
                var delay = result.Exception is HonuaFeatureServerException { RetryAfter: { } retryAfter }
                    ? retryAfter
                    : options.GetDelay(attempt);
                return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
            });
    }

    // Only transport statuses are retried, matching the pre-SDK client: an HTTP-200 error envelope
    // (GeoServicesErrorCode set) is a definitive source answer, and auth statuses never recover.
    private static bool IsRetryableTransportFailure(HonuaFeatureServerException exception)
        => exception.GeoServicesErrorCode is null
            && IsRetryableStatus(exception.StatusCode);

    private static bool IsRetryableRequestFailure(HttpRequestException exception)
        => exception is not GeoServicesAuthenticationException
            && (exception.StatusCode is not { } status || IsRetryableStatus(status));

    private static bool IsRetryableStatus(HttpStatusCode status)
        => (int)status >= 500 || status == HttpStatusCode.TooManyRequests;

    private static string GetSourceFailureMessage(Exception? exception) => exception switch
    {
        null => "Unknown failure",
        HonuaFeatureServerException sdkException => $"HTTP {(int)sdkException.StatusCode}",
        _ => RedactGeoServicesTokenParameters(exception.Message)
    };

    // Source response bodies are never copied into the translated exception.
    private Exception? TranslateSourceException(
        Exception exception,
        string resourceUrl,
        GeoservicesCredentialDescriptor? credentials)
    {
        switch (exception)
        {
            case JsonException:
                return new InvalidOperationException($"Failed to parse ArcGIS JSON from '{RedactGeoServicesTokenParameters(resourceUrl)}'.");

            case HonuaFeatureServerResponseTooLargeException tooLarge:
                return new HttpRequestException(tooLarge.DeclaredContentLength is { } declared
                    ? $"Migration source response declares {declared} bytes, exceeding the {tooLarge.MaxResponseBytes}-byte limit."
                    : $"Migration source response exceeded the {tooLarge.MaxResponseBytes}-byte limit.");

            case HonuaFeatureServerException { GeoServicesErrorCode: { } errorCode } envelope:
                return EvictIfAuthenticationFailure(CreateGeoServicesResponseException(
                    new GeoServicesSourceError
                    {
                        Code = errorCode,
                        Message = string.Equals(envelope.Message, DefaultSdkEnvelopeMessage, StringComparison.Ordinal)
                            ? null
                            : envelope.Message,
                        Details = envelope.Details is { Count: > 0 } details ? [.. details] : null
                    },
                    resourceUrl,
                    credentials), credentials);

            case HonuaFeatureServerException { StatusCode: HttpStatusCode.OK }:
                return new InvalidOperationException("Failed to deserialize response");

            case HonuaFeatureServerException transport:
                var statusCode = (int)transport.StatusCode;
                if (statusCode is 401 or 403 or 498 or 499)
                {
                    return EvictIfAuthenticationFailure(CreateAuthenticationException(statusCode, resourceUrl, credentials), credentials);
                }

                return new HttpRequestException(
                    $"Response status code does not indicate success: {statusCode} ({transport.StatusCode}).",
                    inner: null,
                    transport.StatusCode);

            default:
                return null;
        }
    }

    // GSR never advertises 0 for maxRecordCount or a wkid; the SDK reports an omitted member as 0.
    private static int? AdvertisedOrNull(int? value) => value is > 0 ? value : null;

    private static bool? GetOptionalSourceBoolean(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } value
            && value.TryGetProperty(name, out var property)
            && property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean()
            : null;

    // A request message can be sent by only one HttpClient, so each SDK request is re-issued as a forwarded message.
    private sealed class SourceTransportHandler(
        HttpClient transport,
        GeoservicesCredentialDescriptor? credentials) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            using var forwarded = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Content = request.Content,
                Version = request.Version,
                VersionPolicy = request.VersionPolicy
            };

            try
            {
                foreach (var header in request.Headers)
                {
                    forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                ApplyAuthorizationHeader(forwarded, credentials);
                return await transport
                    .SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                // The SDK owns and disposes the original request content.
                forwarded.Content = null;
            }
        }
    }
}

#pragma warning disable CA1812
internal sealed record GeoServicesGenerateTokenResponse
{
    [JsonPropertyName("token")]
    public string? Token { get; init; }

    [JsonPropertyName("expires")]
    public long? Expires { get; init; }

    [JsonPropertyName("error")]
    public GeoServicesSourceError? Error { get; init; }
}
#pragma warning restore CA1812

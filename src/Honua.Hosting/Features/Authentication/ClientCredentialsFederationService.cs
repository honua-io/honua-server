// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

// Do not call this for a secret a local store already accepted; on success the IdP token is discarded and an empty role set grants nothing.
internal sealed partial class ClientCredentialsFederationService(
    IHttpClientFactory httpClientFactory,
    IOptions<PortalTokenAuthenticationOptions> tokenOptions,
    ILogger<ClientCredentialsFederationService>? logger = null)
{
    internal const string HttpClientName = "honua-client-credentials-federation";

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly PortalTokenAuthenticationOptions _tokenOptions = tokenOptions.Value;
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    public bool FederationEnabled
    {
        get
        {
            var options = _tokenOptions.OAuth2.ClientCredentialsFederation;
            return options.Enabled &&
                !string.IsNullOrWhiteSpace(options.TokenEndpoint) &&
                Uri.TryCreate(options.TokenEndpoint, UriKind.Absolute, out var uri) &&
                string.IsNullOrEmpty(uri.UserInfo) &&
                (uri.Scheme == Uri.UriSchemeHttps || (!options.RequireHttps && uri.Scheme == Uri.UriSchemeHttp));
        }
    }

    // An authentication failure never throws: a non-success, a non-JSON body, or a transport error is a federation miss.
    public async Task<IReadOnlyList<string>?> TryAuthenticateAsync(
        string? clientId,
        string clientSecret,
        string? requestedScope,
        CancellationToken cancellationToken)
    {
        if (!FederationEnabled || string.IsNullOrWhiteSpace(clientSecret))
        {
            return null;
        }

        var options = _tokenOptions.OAuth2.ClientCredentialsFederation;
        var scope = string.IsNullOrWhiteSpace(requestedScope)
            ? options.DefaultScope
            : requestedScope;

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "client_credentials"),
        };
        if (!string.IsNullOrWhiteSpace(clientId))
        {
            form.Add(new KeyValuePair<string, string>("client_id", clientId));
        }

        form.Add(new KeyValuePair<string, string>("client_secret", clientSecret));
        if (!string.IsNullOrWhiteSpace(scope))
        {
            form.Add(new KeyValuePair<string, string>("scope", scope!));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var client = _httpClientFactory.CreateClient(HttpClientName);

        try
        {
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            // The IdP authenticated the client. We only need to confirm a token was
            // issued; the token itself is discarded (ADR-0049: no second token store).
            var body = await OidcBackchannelHttpHandler
                .ReadBoundedBytesAsync(response.Content, OidcBackchannelHttpHandler.MaxMetadataDocumentBytes, cancellationToken)
                .ConfigureAwait(false);
            var payload = JsonSerializer.Deserialize(body, ClientCredentialsFederationJsonContext.Default.FederatedTokenResponse);

            if (payload is null || string.IsNullOrWhiteSpace(payload.AccessToken))
            {
                return null;
            }

            return options.GrantedRoles;
        }
        catch (JsonException exception)
        {
            // A 2xx body that is not a token document is a federation miss.
            FederationFailure(_logger, "invalid_json", SafeEndpoint(options.TokenEndpoint), exception);
            return null;
        }
        catch (InvalidOperationException exception)
        {
            // Oversized token response body is treated as a federation miss.
            FederationFailure(_logger, "response_too_large", SafeEndpoint(options.TokenEndpoint), exception);
            return null;
        }
        catch (HttpRequestException exception)
        {
            FederationFailure(_logger, "transport_error", SafeEndpoint(options.TokenEndpoint), exception);
            return null;
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Timeout reaching the IdP — treat as a federation miss, not a 500.
            FederationFailure(_logger, "timeout", SafeEndpoint(options.TokenEndpoint), exception);
            return null;
        }
    }

    private static string SafeEndpoint(string? endpoint)
        => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}"
            : "unknown";

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Client-credentials federation token request failed ({FailureKind}) at {Endpoint}; treating as authentication miss.")]
    private static partial void FederationFailure(
        ILogger logger, string failureKind, string endpoint, Exception exception);
}

internal sealed record FederatedTokenResponse
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; init; }
}

[JsonSerializable(typeof(FederatedTokenResponse))]
internal sealed partial class ClientCredentialsFederationJsonContext : JsonSerializerContext
{
}

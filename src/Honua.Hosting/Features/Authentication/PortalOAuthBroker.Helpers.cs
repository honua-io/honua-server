// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Infrastructure.Validation;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Infrastructure.Authentication;

[Flags]
internal enum DiscoveryEndpointPolicy
{
    Strict = 0,
    AllowHttp = 1,
    AllowPrivateNetworks = 2,
}

internal enum PortalOAuthIdpRefreshStatus
{
    Succeeded = 0,
    Rejected = 1,
    Unavailable = 2,
}

internal sealed record PortalOAuthIdpRefreshRequest(
    string ProviderKey,
    string IdpRefreshToken,
    PortalOAuthPrincipal ExpectedPrincipal);

internal sealed class PortalOAuthIdpRefreshResult
{
    public required PortalOAuthIdpRefreshStatus Status { get; init; }

    public PortalOAuthPrincipal? Principal { get; init; }

    public string? IdpRefreshToken { get; init; }

    public string? Error { get; init; }

    public string? ErrorDescription { get; init; }

    public static PortalOAuthIdpRefreshResult Succeeded(PortalOAuthPrincipal principal, string idpRefreshToken)
        => new() { Status = PortalOAuthIdpRefreshStatus.Succeeded, Principal = principal, IdpRefreshToken = idpRefreshToken };

    public static PortalOAuthIdpRefreshResult Rejected(string error, string description)
        => new() { Status = PortalOAuthIdpRefreshStatus.Rejected, Error = error, ErrorDescription = description };

    public static PortalOAuthIdpRefreshResult Unavailable(string error, string description)
        => new() { Status = PortalOAuthIdpRefreshStatus.Unavailable, Error = error, ErrorDescription = description };
}

internal interface IPortalOAuthIdpRefresher
{
    Task<PortalOAuthIdpRefreshResult> RefreshAsync(
        PortalOAuthIdpRefreshRequest request,
        CancellationToken cancellationToken);
}

internal sealed class PortalOAuthBrokerDependencies
{
    public required IOptions<OidcAuthenticationOptions> OidcOptions { get; init; }

    public required OidcPortalCredentialVerifier OidcCredentialVerifier { get; init; }

    public required PortalOAuthStore Store { get; init; }

    public required IHttpClientFactory HttpClientFactory { get; init; }

    public required ILogger<PortalOAuthBroker> Logger { get; init; }

    public IOidcRuntimeProviderSource? RuntimeProviders { get; init; }

    public IHostEnvironment? HostEnvironment { get; init; }
}

internal sealed partial class PortalOAuthBroker
{
    private async Task<(PortalOAuthBrokerSession? Session, PortalOAuthCallbackResult? Failure)> ConsumeBrokerSessionAsync(
        string combinedState,
        CancellationToken cancellationToken)
    {
        // Split on the LAST '.' for existing sessions whose idpState used the RFC
        // 3986 unreserved alphabet, including '.'. Newly minted state and the
        // brokerSessionId are lowercase hex, but accepting the earlier format
        // avoids invalidating a login already in progress during an upgrade.
        var separator = combinedState.LastIndexOf('.');
        if (separator <= 0 || separator >= combinedState.Length - 1)
        {
            PortalOAuthLog.CallbackRejected(_logger, "malformed state");
            return (null, PortalOAuthCallbackResult.Failure("invalid_request", "Authorization state is malformed."));
        }

        var idpState = combinedState[..separator];
        var brokerSessionId = combinedState[(separator + 1)..];
        var session = await _store.ConsumeBrokerSessionAsync(brokerSessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || !CryptographicEquals(session.IdpState, idpState))
        {
            PortalOAuthLog.CallbackRejected(_logger, "unknown or expired broker session");
            return (null, PortalOAuthCallbackResult.Failure("access_denied", "Authorization session is invalid or expired."));
        }

        return (session, null);
    }

    private async Task<(OidcIdpTokenResponse? Tokens, PortalOAuthCallbackResult? Failure)> ExchangeValidatedIdpCodeAsync(
        CallbackTokenExchange exchange,
        CancellationToken cancellationToken)
    {
        OidcIdpTokenResponse? idpTokens;
        try
        {
            var discovery = await GetDiscoveryDocumentAsync(exchange.Provider.Authority!, cancellationToken).ConfigureAwait(false);
            var tokenEndpointPolicy = BuildDiscoveredEndpointPolicy(discovery.TokenEndpoint, exchange.Provider.Authority);
            if (!await IsValidDiscoveryEndpointAsync(discovery.TokenEndpoint, tokenEndpointPolicy, cancellationToken).ConfigureAwait(false))
            {
                return (null, ClientRedirectFailure(exchange.Session, "server_error", "Identity provider is unavailable."));
            }

            idpTokens = await ExchangeIdpCodeAsync(
                discovery.TokenEndpoint,
                exchange.Provider,
                exchange.IdpCode,
                exchange.Session.IdpCodeVerifier,
                exchange.CallbackUri,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            PortalOAuthLog.ProviderUnavailable(_logger, exchange.Provider.Key, ex);
            return (null, ClientRedirectFailure(exchange.Session, "server_error", "Identity provider is unavailable."));
        }

        if (idpTokens is null)
        {
            PortalOAuthLog.CallbackRejected(_logger, "IdP code exchange failed");
            return (null, ClientRedirectFailure(exchange.Session, "access_denied", "Authentication failed with the identity provider."));
        }

        return (idpTokens, null);
    }

    // The bridge already exchanged an IdP code. Validate the ID token with the
    // OIDC verifier directly and verify its nonce matches the broker session.
    private async Task<(PortalCredentialPrincipal? Principal, PortalOAuthCallbackResult? Failure)> VerifyCallbackIdentityAsync(
        PortalOAuthBrokerSession session,
        string? idpToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idpToken))
        {
            return (null, ClientRedirectFailure(session, "access_denied", "Identity provider returned no usable token."));
        }

        var verified = await _oidcCredentialVerifier
            .VerifyForProviderAsync(session.ProviderKey, idpToken, cancellationToken)
            .ConfigureAwait(false);
        if (verified is null)
        {
            PortalOAuthLog.CallbackRejected(_logger, "principal verification failed");
            return (null, ClientRedirectFailure(session, "access_denied", "Authentication failed."));
        }

        if (string.IsNullOrWhiteSpace(session.IdpNonce) ||
            ReadSingleNonceClaim(idpToken) is not { } tokenNonce ||
            !CryptographicEquals(session.IdpNonce, tokenNonce))
        {
            PortalOAuthLog.CallbackRejected(_logger, "ID token nonce verification failed");
            return (null, ClientRedirectFailure(session, "access_denied", "Authentication failed."));
        }

        return (verified, null);
    }

    private async Task<PortalOAuthCallbackResult> IssueAuthorizationCodeRedirectAsync(
        PortalOAuthBrokerSession session,
        VerifiedCallbackIdentity identity,
        CancellationToken cancellationToken)
    {
        var normalizedRefreshToken = string.IsNullOrWhiteSpace(identity.IdpRefreshToken)
            ? null
            : identity.IdpRefreshToken.Trim();
        var code = new PortalOAuthAuthorizationCode
        {
            ClientId = session.ClientId,
            RedirectUri = session.RedirectUri,
            CodeChallenge = session.ClientCodeChallenge,
            CodeChallengeMethod = session.ClientCodeChallengeMethod,
            ExpirationMinutes = session.ExpirationMinutes,
            Principal = PortalOAuthPrincipal.From(identity.Principal),
            ProviderKey = normalizedRefreshToken is null ? null : identity.ProviderKey,
            IdpRefreshToken = normalizedRefreshToken,
            ExpiresAt = DateTimeOffset.UtcNow.Add(AuthorizationCodeLifetime),
        };

        var codeValue = await _store.CreateAuthorizationCodeAsync(code, cancellationToken).ConfigureAwait(false);
        if (_logger.IsEnabled(LogLevel.Information))
        {
#pragma warning disable CA1873 // LogValueRedactor.Hash only invoked inside the IsEnabled gate above.
            PortalOAuthLog.CodeIssued(_logger, LogValueRedactor.Hash(identity.Principal.PrincipalId), identity.ProviderKey);
#pragma warning restore CA1873
        }

        var redirect = QueryHelpers.AddQueryString(
            session.RedirectUri,
            new Dictionary<string, string?>
            {
                ["code"] = codeValue,
                ["state"] = session.ClientState,
            });

        return PortalOAuthCallbackResult.Success(redirect);
    }

    private static string? ReadSingleNonceClaim(string token)
    {
        var handler = new JsonWebTokenHandler();
        if (!handler.CanReadToken(token))
        {
            return null;
        }

        JsonWebToken jwt;
        try
        {
            jwt = handler.ReadJsonWebToken(token);
        }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException)
        {
            return null;
        }

        string? found = null;
        foreach (var claim in jwt.Claims)
        {
            if (!string.Equals(claim.Type, JwtRegisteredClaimNames.Nonce, StringComparison.Ordinal))
            {
                continue;
            }

            if (found is not null)
            {
                return null;
            }

            found = claim.Value;
        }

        return string.IsNullOrWhiteSpace(found) ? null : found;
    }

    internal static async Task<bool> IsValidDiscoveryEndpointAsync(
        string? url,
        DiscoveryEndpointPolicy policy,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var allowPrivateNetworks = (policy & DiscoveryEndpointPolicy.AllowPrivateNetworks) != 0;
        var requireHttps = (policy & DiscoveryEndpointPolicy.AllowHttp) == 0;
        var validation = await OutboundHttpUrlValidator
            .ValidateAsync(url, allowPrivateNetworks, cancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid || validation.Uri is null)
        {
            return false;
        }

        return !requireHttps || string.Equals(validation.Uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsValidHttpsBrowserRedirectEndpoint(string? url)
        => ParseBrowserRedirectUri(url) is { } uri
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    internal static bool IsValidHttpOrHttpsBrowserRedirectEndpoint(string? url)
        => ParseBrowserRedirectUri(url) is { } uri
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));

    private static Uri? ParseBrowserRedirectUri(string? url)
        => !string.IsNullOrWhiteSpace(url)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : null;

    private static DiscoveryEndpointPolicy BuildDiscoveryPolicy(
        OidcAuthenticationOptions options,
        IHostEnvironment? hostEnvironment)
    {
        var policy = options.RequireHttps ? DiscoveryEndpointPolicy.Strict : DiscoveryEndpointPolicy.AllowHttp;
        if (OidcBackchannelHttpHandler.AllowsPrivateNetworks(hostEnvironment)
            || options.AllowPrivateNetworkAuthorities)
        {
            policy |= DiscoveryEndpointPolicy.AllowPrivateNetworks;
        }

        return policy;
    }

    // In Production with private-network authorities opted in, only endpoints sharing the configured
    // authority's origin may resolve to private addresses; off-origin endpoints stay public-only.
    private DiscoveryEndpointPolicy BuildDiscoveredEndpointPolicy(string? endpoint, string? authority)
    {
        var policy = _oidcOptions.RequireHttps ? DiscoveryEndpointPolicy.Strict : DiscoveryEndpointPolicy.AllowHttp;
        if (_environmentAllowsPrivateNetworks
            || (_oidcOptions.AllowPrivateNetworkAuthorities
                && Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri)
                && OidcBackchannelHttpHandler.IsSameAuthorityOrigin(endpointUri, authority)))
        {
            policy |= DiscoveryEndpointPolicy.AllowPrivateNetworks;
        }

        return policy;
    }

    internal static bool CryptographicEquals(string? a, string? b)
        => a is not null
            && b is not null
            && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(a),
                Encoding.UTF8.GetBytes(b));

    private sealed class AuthorizeUrlRequest
    {
        public required string AuthorizationEndpoint { get; init; }

        public required OidcProviderRegistration Provider { get; init; }

        public required string RedirectUri { get; init; }

        public required string State { get; init; }

        public required string Nonce { get; init; }

        public required string CodeChallenge { get; init; }
    }

    private sealed class CallbackTokenExchange
    {
        public required PortalOAuthBrokerSession Session { get; init; }

        public required OidcProviderRegistration Provider { get; init; }

        public required string IdpCode { get; init; }

        public required string CallbackUri { get; init; }
    }

    private static (PortalOAuthBrokerSession Session, string IdpChallenge) CreateBrokerSession(
        OidcProviderRegistration provider,
        PortalOAuthAuthorizeRequest request)
    {
        var idpState = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var idpNonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var idpVerifier = GenerateRandomString(64);
        var idpChallenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(idpVerifier)));
        var session = new PortalOAuthBrokerSession
        {
            ProviderKey = provider.Key,
            ClientId = request.ClientId,
            RedirectUri = request.RedirectUri,
            ClientState = request.State,
            ClientCodeChallenge = request.CodeChallenge,
            ClientCodeChallengeMethod = request.CodeChallengeMethod,
            ExpirationMinutes = request.ExpirationMinutes,
            IdpState = idpState,
            IdpCodeVerifier = idpVerifier,
            IdpNonce = idpNonce,
            ExpiresAt = DateTimeOffset.UtcNow.Add(BrokerSessionLifetime),
        };
        return (session, idpChallenge);
    }

    private async Task<(OidcIdpTokenResponse? Tokens, PortalOAuthIdpRefreshResult? Failure)> RequestIdpRefreshTokensAsync(
        OidcProviderRegistration provider,
        string idpRefreshToken,
        CancellationToken cancellationToken)
    {
        try
        {
            var discovery = await GetDiscoveryDocumentAsync(provider.Authority!, cancellationToken).ConfigureAwait(false);
            var tokenEndpointPolicy = BuildDiscoveredEndpointPolicy(discovery.TokenEndpoint, provider.Authority);
            if (!await IsValidDiscoveryEndpointAsync(discovery.TokenEndpoint, tokenEndpointPolicy, cancellationToken).ConfigureAwait(false))
            {
                return (null, PortalOAuthIdpRefreshResult.Unavailable("temporarily_unavailable", "Identity provider is unavailable."));
            }

            return await PostIdpRefreshFormAsync(
                new IdpRefreshPostRequest(discovery.TokenEndpoint, provider, idpRefreshToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            PortalOAuthLog.ProviderUnavailable(_logger, provider.Key, ex);
            return (null, PortalOAuthIdpRefreshResult.Unavailable("temporarily_unavailable", "Identity provider is temporarily unavailable."));
        }
    }

    private sealed record IdpRefreshPostRequest(
        string TokenEndpoint,
        OidcProviderRegistration Provider,
        string IdpRefreshToken);

    private async Task<(OidcIdpTokenResponse? Tokens, PortalOAuthIdpRefreshResult? Failure)> PostIdpRefreshFormAsync(
        IdpRefreshPostRequest post,
        CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = post.Provider.ClientId!,
            ["refresh_token"] = post.IdpRefreshToken,
        };
        if (!string.IsNullOrWhiteSpace(post.Provider.ClientSecret))
        {
            form["client_secret"] = post.Provider.ClientSecret;
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var content = new FormUrlEncodedContent(form);
        using var response = await client.PostAsync(post.TokenEndpoint, content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            return status >= 500 || status == 429
                ? (null, PortalOAuthIdpRefreshResult.Unavailable("temporarily_unavailable", "Identity provider is temporarily unavailable."))
                : (null, PortalOAuthIdpRefreshResult.Rejected("invalid_grant", "The identity provider credential is no longer valid."));
        }

        var tokens = await response.Content
            .ReadFromJsonAsync(PortalOAuthBrokerJsonContext.Default.OidcIdpTokenResponse, cancellationToken)
            .ConfigureAwait(false);
        return (tokens, null);
    }

    private static bool MatchesOriginalIdentity(PortalCredentialPrincipal refreshed, PortalOAuthPrincipal original)
    {
        if (!string.Equals(refreshed.PrincipalId, original.PrincipalId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(original.Source?.Reference)
            && !string.Equals(refreshed.Source?.Reference, original.Source.Reference, StringComparison.Ordinal))
        {
            return false;
        }

        return refreshed.Source?.ExpiresAt is not null;
    }

    private readonly record struct VerifiedCallbackIdentity(
        PortalCredentialPrincipal Principal,
        string ProviderKey,
        string? IdpRefreshToken = null);
}

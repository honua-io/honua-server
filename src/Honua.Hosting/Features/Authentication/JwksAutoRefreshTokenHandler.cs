// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Infrastructure.Authentication;

internal readonly record struct JwksRefreshOptions
{
    public TimeSpan UnknownKidRefreshCooldown { get; init; }
    public TimeProvider? TimeProvider { get; init; }
    public ILogger? Logger { get; init; }
    public TimeSpan? AutomaticRefreshInterval { get; init; }
    public TimeSpan? RefreshTimeout { get; init; }
    public HttpClient? BackchannelHttpClient { get; init; }
}

internal enum JwksRefreshOutcome
{
    UnknownIssuer,
    AlreadyKnown,
    Refreshed,
    Throttled,
    Failed
}

internal readonly record struct JwksRefreshResult(
    JwksRefreshOutcome Outcome,
    OpenIdConnectConfiguration? Configuration = null,
    TimeSpan RetryAfter = default);

// Retries JWT signature validation once after a rate-limited on-demand JWKS refresh when a
// configured issuer rotates to an unknown signing key ID (kid), avoiding a 401 rotation window
// while keeping full JwtBearerHandler post-validation (claims, provenance, replay protection).
internal sealed class JwksAutoRefreshTokenHandler : JsonWebTokenHandler
{
    private readonly MultiAuthorityConfigurationManager _configurationManager;

    public JwksAutoRefreshTokenHandler(MultiAuthorityConfigurationManager configurationManager)
    {
        _configurationManager = configurationManager ?? throw new ArgumentNullException(nameof(configurationManager));
        MapInboundClaims = false;
    }

    public override async Task<TokenValidationResult> ValidateTokenAsync(
        string token,
        TokenValidationParameters validationParameters)
    {
        var initial = await base.ValidateTokenAsync(token, validationParameters).ConfigureAwait(false);
        if (initial.IsValid || ResolveUnknownKidTarget(token, initial.Exception) is not { } target)
        {
            return initial;
        }

        var refresh = await _configurationManager
            .TryRefreshForUnknownKidAsync(target.Issuer, target.Kid, CancellationToken.None)
            .ConfigureAwait(false);
        if (refresh.Outcome is not (JwksRefreshOutcome.Refreshed or JwksRefreshOutcome.AlreadyKnown)
            || refresh.Configuration is null)
        {
            return initial;
        }

        var refreshedParameters = validationParameters.Clone();
        refreshedParameters.IssuerSigningKeys = null;
        _configurationManager.BindIssuerSigningKeys(refreshedParameters);
        return await base.ValidateTokenAsync(token, refreshedParameters).ConfigureAwait(false);
    }

    private (string Issuer, string Kid)? ResolveUnknownKidTarget(string token, Exception? exception)
    {
        if (exception is not (SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(token) || !CanReadToken(token))
        {
            return null;
        }

        var jwt = ReadJsonWebToken(token);
        if (string.IsNullOrWhiteSpace(jwt.Issuer) || string.IsNullOrWhiteSpace(jwt.Kid))
        {
            return null;
        }

        return _configurationManager.HasUnknownKid(jwt.Issuer, jwt.Kid)
            ? (jwt.Issuer, jwt.Kid)
            : null;
    }
}

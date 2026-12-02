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
        if (initial.IsValid || !TryGetUnknownKidTarget(token, initial.Exception, out var target))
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
        refreshedParameters.IssuerSigningKeys = refresh.Configuration.SigningKeys;
        return await base.ValidateTokenAsync(token, refreshedParameters).ConfigureAwait(false);
    }

    private bool TryGetUnknownKidTarget(
        string token,
        Exception? exception,
        out (string Issuer, string Kid) target)
    {
        target = default;

        if (exception is not (SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(token) || !CanReadToken(token))
        {
            return false;
        }

        var jwt = ReadJsonWebToken(token);
        if (string.IsNullOrWhiteSpace(jwt.Issuer) || string.IsNullOrWhiteSpace(jwt.Kid))
        {
            return false;
        }

        if (!_configurationManager.HasUnknownKid(jwt.Issuer, jwt.Kid))
        {
            return false;
        }

        target = (jwt.Issuer, jwt.Kid);
        return true;
    }
}

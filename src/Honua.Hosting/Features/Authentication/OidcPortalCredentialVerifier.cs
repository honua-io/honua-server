// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Security.Claims;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Infrastructure.Authentication;

internal sealed class OidcConfigurationManagerCache
{
    private readonly ConcurrentDictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> _managers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<HttpClient> _httpClientProvider;

    public OidcConfigurationManagerCache()
        : this(OidcBackchannelHttpHandler.GetSharedPublicOnlyClient)
    {
    }

    private OidcConfigurationManagerCache(Func<HttpClient> httpClientProvider)
    {
        _httpClientProvider = httpClientProvider;
    }

    internal static OidcConfigurationManagerCache CreateForEnvironment(IHostEnvironment? environment)
        => new(() => OidcBackchannelHttpHandler.GetSharedClientForEnvironment(environment));

    internal static OidcConfigurationManagerCache CreateForOidc(OidcBackchannelHandlerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (OidcBackchannelHttpHandler.AllowsPrivateNetworks(options.Environment))
        {
            return CreateAllowingPrivateNetworks();
        }

        var sharedClient = new Lazy<HttpClient>(() => OidcBackchannelHttpHandler.CreateClientForOidc(options));
        return new(() => sharedClient.Value);
    }

    internal static OidcConfigurationManagerCache CreateAllowingPrivateNetworks()
        => new(OidcBackchannelHttpHandler.GetSharedClientAllowingPrivateNetworks);

    internal static OidcConfigurationManagerCache CreatePublicOnly()
        => new(OidcBackchannelHttpHandler.GetSharedPublicOnlyClient);

    public ConfigurationManager<OpenIdConnectConfiguration> GetOrCreate(
        string metadataAddress,
        bool requireHttps)
    {
        return _managers.GetOrAdd(metadataAddress, addr =>
            new ConfigurationManager<OpenIdConnectConfiguration>(
                addr,
                new OpenIdConnectConfigurationRetriever(),
                new HttpDocumentRetriever(_httpClientProvider()) { RequireHttps = requireHttps }));
    }
}

// The compatibility password parameter carries an existing OIDC token, so the server does not use an IdP resource-owner password grant.
internal sealed class OidcPortalCredentialVerifier : IPortalCredentialVerifier
{
    private const string TenantIdClaimType = "tenant_id";
    private const string AzureTenantClaimType = "tid";

    private readonly OidcAuthenticationOptions _oidcOptions;
    private readonly IClaimsTransformation _claimsTransformation;
    private readonly ILogger<OidcPortalCredentialVerifier> _logger;
    private readonly OidcConfigurationManagerCache _configurationManagerCache;
    private readonly IOidcRuntimeProviderSource? _runtimeProviders;
    private readonly ITokenReplayStore? _replays;
    private readonly JsonWebTokenHandler _handler = new();

    // A null catalog validates only the providers named in options, and the singleton cache exists so JWKS is not fetched on every check.
    public OidcPortalCredentialVerifier(
        IOptions<OidcAuthenticationOptions> oidcOptions,
        IClaimsTransformation claimsTransformation,
        OidcConfigurationManagerCache configurationManagerCache,
        ILogger<OidcPortalCredentialVerifier> logger,
        IOidcRuntimeProviderSource? runtimeProviders = null,
        ITokenReplayStore? replays = null)
    {
        ArgumentNullException.ThrowIfNull(oidcOptions);
        ArgumentNullException.ThrowIfNull(configurationManagerCache);
        _oidcOptions = oidcOptions.Value ?? throw new ArgumentNullException(nameof(oidcOptions));
        _claimsTransformation = claimsTransformation ?? throw new ArgumentNullException(nameof(claimsTransformation));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configurationManagerCache = configurationManagerCache;
        _runtimeProviders = runtimeProviders;
        _replays = replays;
    }

    public Task<PortalCredentialPrincipal?> VerifyAsync(
        string username,
        string password,
        CancellationToken cancellationToken)
        => VerifyCoreAsync(username, password, providerKey: null, cancellationToken);

    public Task<PortalCredentialPrincipal?> VerifyForProviderAsync(
        string providerKey,
        string token,
        CancellationToken cancellationToken)
        => VerifyCoreAsync(username: string.Empty, token, providerKey, cancellationToken);

    private async Task<PortalCredentialPrincipal?> VerifyCoreAsync(
        string username,
        string password,
        string? providerKey,
        CancellationToken cancellationToken)
    {
        if (!_oidcOptions.Enabled || string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        var result = await ValidateSourceTokenAsync(password, providerKey, cancellationToken).ConfigureAwait(false);
        if (result?.ClaimsIdentity is not { } identity)
        {
            return null;
        }

        var hasHumanSession = InteractiveSessionPrincipal.HasVerifiedHumanSessionEvidence(
            identity,
            _oidcOptions.ClaimsMapping.UserIdClaimType);

        // Normalize provider claims through the shared OIDC transformation so the
        // projected roles/name match a direct OIDC session exactly.
        var principal = new ClaimsPrincipal(identity);
        principal = await _claimsTransformation.TransformAsync(principal).ConfigureAwait(false);
        if (principal.Identity is not { IsAuthenticated: true })
        {
            // Managed membership turns a deprovisioned or unreachable account into an
            // unauthenticated principal. That result must not still mint a portal token.
            OidcAuthenticationLog.PortalCredentialRejected(_logger, "principal is not authenticated");
            return null;
        }

        var verifiedSubject = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue("sub")
            ?? principal.FindFirstValue("oid");
        var principalId = verifiedSubject ?? (string.IsNullOrWhiteSpace(username) ? null : username);

        if (string.IsNullOrWhiteSpace(principalId))
        {
            OidcAuthenticationLog.PortalCredentialRejected(_logger, "no subject claim");
            return null;
        }

        var readableLogin = ServiceDataEditorAuthorization.ResolveReadableLogin(principal);
        var displayName = principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue("name")
            ?? readableLogin;

        var tenantClaim = principal.FindFirst(TenantIdClaimType)
            ?? principal.FindFirst(AzureTenantClaimType);
        var tenantId = tenantClaim?.Value;

        var roles = principal.FindAll(ClaimTypes.Role)
            .Select(static c => c.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Carry the transformation's provenance marker so the issued token knows whether its
        // roles depend on an entitlement that can expire.
        var rolesMappingMarker = principal.FindFirst(OidcClaimsTransformation.RolesFromClaimsMappingClaimType);
        var rolesRequireClaimsMapping = rolesMappingMarker is not null;
        var rolesDependOnlyOnRoleClaimSelection = string.Equals(
            rolesMappingMarker?.Value,
            OidcClaimsTransformation.RoleClaimSelectionProvenance,
            StringComparison.Ordinal);
        var rolesWithoutClaimsMapping = rolesRequireClaimsMapping
            ? principal.FindAll(OidcClaimsTransformation.RolesWithoutClaimsMappingClaimType)
                .Select(static claim => claim.Value)
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : null;

        // Same provenance question for the tenant: a CustomMappings entry can synthesize it,
        // and a mapping-derived tenant that outlives the entitlement authorizes another
        // tenant's data.
        var tenantMappingMarker = principal.FindFirst(
            OidcClaimsTransformation.TenantFromClaimsMappingClaimType);
        var markerNamesKnownClaimType = tenantMappingMarker?.Value is TenantIdClaimType or AzureTenantClaimType;
        var tenantRequiresClaimsMapping = tenantMappingMarker is not null &&
            (!markerNamesKnownClaimType || tenantClaim is null ||
                string.Equals(tenantMappingMarker.Value, tenantClaim.Type, StringComparison.Ordinal));

        // Bind the issued portal token to the bridged token's own expiry so it can never
        // outlive the credential it was minted from. The issuer/subject pair records
        // which identity it came from; no token material is kept.
        var bridged = result.SecurityToken as JsonWebToken;
        var bridgedExpiry = bridged?.ValidTo is { } validTo && validTo != DateTime.MinValue
            ? new DateTimeOffset(DateTime.SpecifyKind(validTo, DateTimeKind.Utc))
            : (DateTimeOffset?)null;

        // OIDC lifetime validation permits clock skew, but a derived credential must
        // have a future expiry. Refuse an already-expired source instead of issuing
        // an unusable portal token or passing a past expiration to distributed cache.
        if (bridgedExpiry is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
        {
            OidcAuthenticationLog.PortalCredentialRejected(_logger, "source token expired");
            return null;
        }

        // Recorded only once every check has passed, so a refused exchange leaves no replay marker.
        var replay = new ExchangedTokenReplayContext(_oidcOptions.TokenValidation, _replays, _logger);
        if (!await OidcAuthenticationExtensions.TryAdmitExchangedTokenAsync(result.SecurityToken, replay, cancellationToken)
            .ConfigureAwait(false))
        {
            OidcAuthenticationLog.PortalCredentialRejected(_logger, "replay protection refused the source token");
            return null;
        }

        return new PortalCredentialPrincipal(
            principalId, displayName, tenantId, roles, rolesRequireClaimsMapping,
            tenantRequiresClaimsMapping, rolesWithoutClaimsMapping,
            Source: new PortalCredentialSource(
                PortalCredentialSourceKind.FederatedToken,
                Reference: $"{bridged?.Issuer}|{principalId}",
                Version: null,
                ExpiresAt: bridgedExpiry)
            {
                HasVerifiedPersonalSubject = hasHumanSession
                    && !string.IsNullOrWhiteSpace(verifiedSubject)
                    && !string.IsNullOrWhiteSpace(bridged?.Issuer),
            })
        {
            RolesDependOnlyOnRoleClaimSelection = rolesDependOnlyOnRoleClaimSelection,
            Username = readableLogin,
        };
    }

    // The exchange is an HTTP API admission of the source token: VerifyCoreAsync records it in the
    // replay store, so a token already admitted on another surface is a replay here.
    private async Task<TokenValidationResult?> ValidateSourceTokenAsync(
        string token,
        string? providerKey,
        CancellationToken cancellationToken)
    {
        var parameters = await ResolveParametersAsync(providerKey, cancellationToken).ConfigureAwait(false);
        if (parameters is null)
        {
            return null;
        }

        var result = await _handler.ValidateTokenAsync(token, parameters).ConfigureAwait(false);
        if (!result.IsValid || result.ClaimsIdentity is null)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
#pragma warning disable CA1873 // Reason string only evaluated inside the IsEnabled gate above.
                OidcAuthenticationLog.PortalCredentialRejected(_logger, result.Exception?.GetType().Name ?? "invalid token");
#pragma warning restore CA1873
            }

            return null;
        }

        return result;
    }

    private async Task<TokenValidationParameters?> ResolveParametersAsync(
        string? providerKey,
        CancellationToken cancellationToken)
    {
        var built = OidcTokenValidationParametersFactory.Build(_oidcOptions, _runtimeProviders);
        var parameters = built.Parameters;
        var authorities = built.Authorities;

        if (!string.IsNullOrWhiteSpace(providerKey))
        {
            if (!OidcProviderCatalog.TryResolveProvider(
                    _oidcOptions,
                    providerKey,
                    out var provider,
                    _runtimeProviders)
                || string.IsNullOrWhiteSpace(provider.Authority))
            {
                OidcAuthenticationLog.PortalCredentialRejected(_logger, "provider was not found");
                return null;
            }

            parameters = OidcTokenValidationParametersFactory.NarrowToProvider(parameters, provider, _oidcOptions);
            authorities = [provider.Authority.Trim().TrimEnd('/')];
        }

        if (parameters.IssuerSigningKey is not null)
        {
            // Static symmetric signing key: no metadata discovery. Issuer and audience
            // pairing above still apply, including a selected provider.
            return parameters;
        }

        if (authorities.Count == 0)
        {
            return null;
        }

        var keysByIssuer = new Dictionary<string, List<SecurityKey>>(StringComparer.OrdinalIgnoreCase);
        Exception? firstFailure = null;
        foreach (var authority in authorities)
        {
            var metadataAddress = authority.TrimEnd('/') + "/.well-known/openid-configuration";
            try
            {
                var configuration = await _configurationManagerCache
                    .GetOrCreate(metadataAddress, _oidcOptions.RequireHttps)
                    .GetConfigurationAsync(cancellationToken)
                    .ConfigureAwait(false);
                var signingKeys = configuration.SigningKeys?.ToList() ?? [];
                if (signingKeys.Count == 0)
                {
                    continue;
                }

                // RFC 8414 §3.3 / OIDC Discovery §4.3: ignore discovery documents whose advertised
                // issuer does not match the queried authority or its configured aliases.
                if (!MultiAuthorityConfigurationManager.IsAllowedDiscoveryIssuer(
                        configuration.Issuer,
                        authority,
                        ResolveIssuerAliases(authority)))
                {
                    continue;
                }

                // Bind the keys to the discovery issuer and to the authority URL. A union
                // assigned to IssuerSigningKeys would let issuer A's token validate with
                // issuer B's key, and a null resolver result falls back to that union.
                MultiAuthorityConfigurationManager.AddIssuerKeys(keysByIssuer, configuration.Issuer, signingKeys);
                MultiAuthorityConfigurationManager.AddIssuerKeys(keysByIssuer, authority, signingKeys);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One unreachable authority must not hide the keys of the others.
                firstFailure ??= ex;
            }
        }

        if (keysByIssuer.Count == 0)
        {
            OidcAuthenticationLog.PortalCredentialMetadataUnavailable(
                _logger,
                firstFailure?.Message ?? "no signing keys");
            return null;
        }

        var merged = parameters.Clone();
        merged.IssuerSigningKeys = null;
        merged.TryAllIssuerSigningKeys = false;
        merged.IssuerSigningKeyResolver = (_, securityToken, _, _) =>
        {
            var issuer = securityToken?.Issuer;
            if (string.IsNullOrWhiteSpace(issuer))
            {
                return [];
            }

            if (keysByIssuer.TryGetValue(issuer.Trim(), out var matched))
            {
                return matched;
            }

            var trimmed = issuer.Trim().TrimEnd('/');
            return keysByIssuer.TryGetValue(trimmed, out matched) ? matched : [];
        };
        return merged;
    }

    private IReadOnlyList<string>? ResolveIssuerAliases(string authority)
    {
        if (_oidcOptions.AzureAd?.IsValid == true && !string.IsNullOrWhiteSpace(_oidcOptions.AzureAd.TenantId))
        {
            var azureAuthority = $"{_oidcOptions.AzureAd.Instance}{_oidcOptions.AzureAd.TenantId}/v2.0".TrimEnd('/');
            if (string.Equals(authority.Trim().TrimEnd('/'), azureAuthority, StringComparison.OrdinalIgnoreCase))
            {
                return [$"https://sts.windows.net/{_oidcOptions.AzureAd.TenantId}/"];
            }
        }

        return null;
    }
}

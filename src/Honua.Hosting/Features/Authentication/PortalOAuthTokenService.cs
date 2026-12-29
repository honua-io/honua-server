// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

// The bridge does not keep a second token store; the access token is the same cache-backed portal token generateToken issues.
internal sealed partial class PortalOAuthTokenService(
    IPortalTokenIssuer tokenIssuer,
    PortalOAuthStore store,
    IAdminApiKeyStore apiKeyStore,
    IOAuthClientStore clientStore,
    IOAuthScopeCatalogue scopeCatalogue,
    PortalJwtAccessTokenService jwtService,
    ClientCredentialsFederationService federation,
    IOptions<PortalTokenAuthenticationOptions> tokenOptions,
    IPrincipalMembershipSource? membershipSource = null)
{
    private const string AuthorizationCodeGrant = "authorization_code";
    private const string RefreshTokenGrant = "refresh_token";
    private const string ClientCredentialsGrant = "client_credentials";

    // GSR OAuth2 refresh tokens are long lived; clamp to the portal max-token
    // lifetime so a refresh token never outlives the operator's configured ceiling
    // by an unbounded amount. 90 days mirrors the GSR portal default.
    private static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(90);

    private readonly IPortalTokenIssuer _tokenIssuer = tokenIssuer;
    private readonly PortalOAuthStore _store = store;
    private readonly IAdminApiKeyStore _apiKeyStore = apiKeyStore;
    private readonly IOAuthClientStore _clientStore = clientStore;
    private readonly IOAuthScopeCatalogue _scopeCatalogue = scopeCatalogue;
    private readonly PortalJwtAccessTokenService _jwtService = jwtService;
    private readonly ClientCredentialsFederationService _federation = federation;
    private readonly PortalTokenAuthenticationOptions _tokenOptions = tokenOptions.Value;
    private readonly IPrincipalMembershipSource? _membershipSource = membershipSource;
    private readonly PortalOAuthClientBinding _clientBinding = new(clientStore, TimeProvider.System);

    internal IPortalOAuthIdpRefresher? IdpRefresher { get; init; }

    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    // Optional JWT access-token format (ADR-0068): when enabled the issued
    // access_token is a signed JWT whose jti is the cache reference, so revocation
    // and the single request-path validator are preserved. Off by default — the
    // opaque path below is byte-for-byte unchanged.
    private async Task<PortalTokenIssuance> MintAccessTokenAsync(
        PortalTokenIssueRequest issueRequest,
        CancellationToken cancellationToken)
        => _jwtService.JwtEnabled
            ? await _jwtService.IssueAsync(issueRequest, cancellationToken).ConfigureAwait(false)
            : await _tokenIssuer.IssueAsync(issueRequest, cancellationToken).ConfigureAwait(false);

    public async Task<PortalOAuthTokenResult> ExchangeAsync(
        PortalOAuthTokenRequest request,
        string requestBinding,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.GrantType switch
        {
            AuthorizationCodeGrant => await ExchangeAuthorizationCodeAsync(request, requestBinding, cancellationToken).ConfigureAwait(false),
            RefreshTokenGrant => await ExchangeRefreshTokenAsync(request, requestBinding, cancellationToken).ConfigureAwait(false),
            // First-class clients registered in the OAuth client registry are explicitly
            // created by a human platform administrator for client_credentials. The
            // EnableClientCredentials flag continues to gate the Admin API-key fallback
            // and IdP federation so existing deployments do not gain an implicit API-key bridge.
            ClientCredentialsGrant when _tokenOptions.OAuth2.EnableClientCredentials
                => await ExchangeClientCredentialsAsync(request, cancellationToken).ConfigureAwait(false),
            ClientCredentialsGrant when IsRegisteredClientId(request.ClientId)
                => await ExchangeRegisteredClientCredentialsAsync(request, cancellationToken).ConfigureAwait(false),
            _ => PortalOAuthTokenResult.Failure(
                "unsupported_grant_type",
                "Only authorization_code and refresh_token grants are supported."),
        };
    }

    private static bool IsRegisteredClientId(string? clientId)
        => !string.IsNullOrWhiteSpace(clientId) && OAuthClientIdentifiers.HasRegistryShape(clientId);

    private async Task<PortalOAuthTokenResult> ExchangeClientCredentialsAsync(
        PortalOAuthTokenRequest request,
        CancellationToken cancellationToken)
    {
        var secret = request.ClientSecret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            // RFC 6749 §5.2: a missing/invalid client credential is invalid_client.
            return PortalOAuthTokenResult.Failure("invalid_client", "client_secret is required for the client_credentials grant.");
        }

        // Local stores run before federation. A valid Honua client secret or
        // Admin API key is never posted to the external IdP. Federation runs only when
        // both stores miss. IP binding stays after a successful credential check so an
        // unknown secret is invalid_client (RFC 6749 §5.2), never a binding failure.
        // ValidateSecret cannot tell an unknown client from a wrong secret, so a miss
        // still falls through; only a secret the registry or key store accepts is kept
        // on the server.

        // Increment 2 (ADR-0053): the first-class OAuth client registry. The
        // secret is matched against the per-application registry (SHA-256-hashed at
        // rest, revocable, expiry-aware). Roles come from the scope catalogue.
        OAuthClientRecord? client = null;
        if (!string.IsNullOrWhiteSpace(request.ClientId))
        {
            client = await _clientStore
                .ValidateSecretAsync(request.ClientId, secret, cancellationToken)
                .ConfigureAwait(false);
        }

        if (client is not null)
        {
            var registeredIp = RequireClientIp(request);
            if (registeredIp is null)
            {
                return PortalOAuthTokenResult.Failure("invalid_request", "Client IP could not be determined for token binding.");
            }

            return await IssueClientCredentialsAsync(client, request.Scope, registeredIp, cancellationToken)
                .ConfigureAwait(false);
        }

        // Increment 1 backward-compatible fallback (ADR-0053): when no first-class
        // client matches, the client_secret is validated against the existing Admin
        // API-key store — the same SHA-256-hashed, expiry-aware, revocable key that
        // X-API-Key automation already uses. client_id is a human-readable label; the
        // secret alone authenticates.
        var validation = await _apiKeyStore.ValidateAsync(secret, cancellationToken).ConfigureAwait(false);
        if (validation is not null)
        {
            // A token carries roles only, so the key goes through the same canonical
            // rule as the generateToken bridge: a full-admin key maps to the
            // admin role; a constrained key, whose authority lives in claims a token
            // cannot hold, is refused rather than having its permission labels
            // turned into roles. Refusal happens before federation so the key is not
            // disclosed to the IdP.
            var keyRoles = ManagedKeyExchangeAuthority.ResolveTokenRoles(validation.Record);
            if (keyRoles is null)
            {
                return PortalOAuthTokenResult.Failure(
                    "unauthorized_client",
                    "This API key cannot be exchanged for a portal token; use it with X-API-Key.");
            }

            var keyIp = RequireClientIp(request);
            if (keyIp is null)
            {
                return PortalOAuthTokenResult.Failure("invalid_request", "Client IP could not be determined for token binding.");
            }

            var roles = ResolveRoles(keyRoles, request.Scope);
            if (roles is null)
            {
                return PortalOAuthTokenResult.Failure(
                    "invalid_scope",
                    "The requested scope is not granted to this API key.");
            }

            return await MintClientCredentialsTokenAsync(
                new ClientCredentialsMint(validation.Record.Name, roles, keyIp)
                {
                    // Same managed key, same rule as the generateToken bridge: the minted token is
                    // clamped to the key's expiry and stops when the key is revoked or rotated.
                    Source = new PortalCredentialSource(
                        PortalCredentialSourceKind.ManagedApiKey,
                        Reference: validation.Record.Id.ToString("D"),
                        Version: PortalCredentialSourceVersion.ForManagedKey(validation.Record),
                        ExpiresAt: validation.Record.ExpiresAt),
                },
                cancellationToken).ConfigureAwait(false);
        }

        // Increment 3 (ADR-0053): optional IdP federation, only for a credential
        // neither store accepted. A successful exchange means the IdP authenticated the
        // machine identity; Honua mints its own token with the operator-configured roles
        // (no second token store — ADR-0049).
        if (_federation.FederationEnabled)
        {
            var federatedRoles = await _federation
                .TryAuthenticateAsync(request.ClientId, secret, request.Scope, cancellationToken)
                .ConfigureAwait(false);
            if (federatedRoles is not null)
            {
                var federatedIp = RequireClientIp(request);
                if (federatedIp is null)
                {
                    return PortalOAuthTokenResult.Failure("invalid_request", "Client IP could not be determined for token binding.");
                }

                if (string.IsNullOrWhiteSpace(request.ClientId))
                {
                    return PortalOAuthTokenResult.Failure("invalid_request", "A client identifier is required for federated client credentials.");
                }

                return await MintClientCredentialsTokenAsync(
                    new ClientCredentialsMint(request.ClientId.Trim(), federatedRoles, federatedIp)
                    {
                        GrantedScope = request.Scope,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Do not distinguish unknown-client from bad-secret (RFC 6749 §5.2).
        return PortalOAuthTokenResult.Failure("invalid_client", "Client authentication failed.");
    }

    private async Task<PortalOAuthTokenResult> IssueClientCredentialsAsync(
        OAuthClientRecord client,
        string? requestedScope,
        string clientIp,
        CancellationToken cancellationToken)
    {
        // A first-class client must be permitted to use the client_credentials grant.
        // When no grant types are registered the client is unrestricted (back-compat
        // for a registration that omitted them); otherwise the grant must be listed.
        if (client.AllowedGrantTypes.Count > 0 &&
            !client.AllowedGrantTypes.Contains(ClientCredentialsGrant, StringComparer.OrdinalIgnoreCase))
        {
            // RFC 6749 §5.2: the client is not authorized for this grant type.
            return PortalOAuthTokenResult.Failure(
                "unauthorized_client",
                "This client is not authorized to use the client_credentials grant.");
        }

        // Resolve the requested scope to RBAC permissions through the catalogue,
        // bounded by the client's allowed scopes. Unknown/disallowed scopes are
        // dropped — never escalated. The token carries exactly the granted scopes.
        var grant = await _scopeCatalogue
            .ResolveGrantAsync(requestedScope, client.AllowedScopes, cancellationToken)
            .ConfigureAwait(false);

        if (!OAuthClientScopeAuthority.IsGrantable(grant.GrantedPermissions))
        {
            return PortalOAuthTokenResult.Failure("invalid_scope", "The requested scope cannot be granted to a client.");
        }

        var grantedScope = grant.GrantedScopes.Count > 0
            ? string.Join(' ', grant.GrantedScopes)
            : null;

        return await MintClientCredentialsTokenAsync(
            new ClientCredentialsMint(
                client.ClientId,
                OAuthClientScopeAuthority.ResolveRoles(grant.GrantedPermissions),
                clientIp)
            {
                GrantedScope = grantedScope,
                Permissions = grant.GrantedPermissions,
                Source = new PortalCredentialSource(
                    PortalCredentialSourceKind.OAuthClient,
                    Reference: client.Id.ToString("D"),
                    Version: PortalCredentialSourceVersion.ForOAuthClient(client),
                    ExpiresAt: client.ExpiresAt),
            },
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record ClientCredentialsMint(string PrincipalId, IReadOnlyList<string> Roles, string ClientIp)
    {
        public string? GrantedScope { get; init; }

        public PortalCredentialSource? Source { get; init; }

        public IReadOnlyList<string> Permissions { get; init; } = [];
    }

    private async Task<PortalOAuthTokenResult> MintClientCredentialsTokenAsync(
        ClientCredentialsMint mint,
        CancellationToken cancellationToken)
    {
        var (principalId, roles, clientIp) = mint;
        var source = mint.Source;
        var ttlMinutes = ResolveExpirationMinutes(requested: null);
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(ttlMinutes);
        if (source?.ExpiresAt is { } sourceExpiresAt && sourceExpiresAt < expiresAt)
        {
            expiresAt = sourceExpiresAt;
        }

        var issuance = await MintAccessTokenAsync(
            new PortalTokenIssueRequest(
                PrincipalId: principalId,
                DisplayName: principalId,
                TenantId: null,
                Roles: roles,
                ClientType: PortalTokenClientType.Ip,
                BindingValue: clientIp,
                ExpiresAt: expiresAt,
                IsClientCredentials: true,
                Source: source)
            {
                Permissions = mint.Permissions,
            },
            cancellationToken).ConfigureAwait(false);

        var expiresInSeconds = (long)Math.Max(0, (issuance.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds);

        // No refresh token for client_credentials (RFC 6749 §4.4.3): the client simply
        // re-requests with its own secret, avoiding a long-lived secondary credential.
        return PortalOAuthTokenResult.Success(issuance.Token, expiresInSeconds, refreshToken: null, scope: mint.GrantedScope);
    }

    private static string? RequireClientIp(PortalOAuthTokenRequest request)
        => string.IsNullOrWhiteSpace(request.ClientIp) ? null : request.ClientIp;

    private static IReadOnlyList<string>? ResolveRoles(IReadOnlyList<string> keyPermissions, string? requestedScope)
    {
        // scope may only NARROW to roles the key already holds — a requested scope the
        // key lacks is dropped, never escalated (ADR-0053). When a non-empty scope matches
        // no held permission, fail closed with invalid_scope per RFC 6749 §5.2 rather than
        // falling back to the full key permissions.
        if (string.IsNullOrWhiteSpace(requestedScope))
        {
            return keyPermissions;
        }

        var requested = requestedScope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var narrowed = requested
            .Where(scope => keyPermissions.Contains(scope, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return narrowed.Length == 0 ? null : narrowed;
    }

    private async Task<PortalOAuthTokenResult> ExchangeAuthorizationCodeAsync(
        PortalOAuthTokenRequest request,
        string requestBinding,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return PortalOAuthTokenResult.Failure("invalid_request", "Authorization code is required.");
        }

        // RFC 6749 §4.1.3: authenticate confidential clients before consuming the authorization code.
        if (await AuthenticateConfidentialClientAsync(request.ClientId, request.ClientSecret, cancellationToken)
                .ConfigureAwait(false) is { } clientAuthFailure)
        {
            return clientAuthFailure;
        }

        var record = await _store.ConsumeAuthorizationCodeAsync(request.Code, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return PortalOAuthTokenResult.Failure("invalid_grant", "Authorization code is invalid or expired.");
        }

        // RFC 6749 §4.1.3: client_id and redirect_uri bindings are mandatory when the
        // authorization code carries them; omitting them from the token request must not
        // bypass the checks (an attacker who exfiltrates a code would otherwise redeem it
        // without proving they are the legitimate client).
        if (!string.IsNullOrWhiteSpace(record.ClientId))
        {
            if (string.IsNullOrWhiteSpace(request.ClientId))
            {
                return PortalOAuthTokenResult.Failure("invalid_grant", "client_id is required for this authorization code.");
            }

            if (!string.Equals(record.ClientId, request.ClientId, StringComparison.Ordinal))
            {
                return PortalOAuthTokenResult.Failure("invalid_grant", "Authorization code was issued to a different client.");
            }
        }

        if (!string.IsNullOrWhiteSpace(record.RedirectUri))
        {
            if (string.IsNullOrWhiteSpace(request.RedirectUri))
            {
                return PortalOAuthTokenResult.Failure("invalid_grant", "redirect_uri is required because it was included in the authorization request.");
            }

            if (!string.Equals(record.RedirectUri, request.RedirectUri, StringComparison.Ordinal))
            {
                return PortalOAuthTokenResult.Failure("invalid_grant", "redirect_uri does not match the authorization request.");
            }
        }

        if (await RefuseRegisteredClientAsync(record.ClientId, PortalOAuthNamedUserStep.CodeExchange, cancellationToken).ConfigureAwait(false) is { } codeRefusal)
        {
            return codeRefusal;
        }

        // Hard PKCE requirement: when enabled, an authorization code that was
        // issued without a registered code_challenge is rejected outright. Combined
        // with the authorize-endpoint guard this guarantees every code flow has had
        // PKCE — closing the authorization-code interception window for native
        // clients (desktop and mobile GSR clients) that lack a confidential client secret.
        if (_tokenOptions.OAuth2.RequirePkce && string.IsNullOrWhiteSpace(record.CodeChallenge))
        {
            return PortalOAuthTokenResult.Failure("invalid_grant", "PKCE is required: no code_challenge was registered for this authorization code.");
        }

        if (!VerifyPkce(record.CodeChallenge, record.CodeChallengeMethod, request.CodeVerifier))
        {
            return PortalOAuthTokenResult.Failure("invalid_grant", "PKCE verification failed.");
        }

        return await IssueAsync(
            new PortalOAuthIssueContext
            {
                ClientId = record.ClientId,
                Principal = record.Principal,
                RequestedMinutes = record.ExpirationMinutes,
                ClientType = IsNativeRedirect(record.RedirectUri) ? PortalTokenClientType.Bearer : PortalTokenClientType.Referer,
                RequestBinding = IsNativeRedirect(record.RedirectUri) ? string.Empty : requestBinding,
                IncludeRefreshToken = request.IncludeRefreshToken,
                ProviderKey = record.ProviderKey,
                IdpRefreshToken = record.IdpRefreshToken,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<PortalOAuthTokenResult?> AuthenticateConfidentialClientAsync(
        string? clientId,
        string? clientSecret,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return null;
        }

        var registered = await _clientStore.FindByClientIdAsync(clientId, cancellationToken).ConfigureAwait(false);
        if (registered is null || registered.ClientType != OAuthClientType.Confidential)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(clientSecret))
        {
            return PortalOAuthTokenResult.Failure("invalid_client", "client_secret is required for confidential clients.");
        }

        var validated = await _clientStore.ValidateSecretAsync(clientId, clientSecret, cancellationToken).ConfigureAwait(false);
        return validated is null
            ? PortalOAuthTokenResult.Failure("invalid_client", "Client authentication failed.")
            : null;
    }

    // A code or refresh token outlives its authorize request, so the client's
    // registration is re-read: a deleted, revoked or expired client, or one no
    // longer allowed the code flow, cannot redeem or refresh.
    private async Task<PortalOAuthTokenResult?> RefuseRegisteredClientAsync(
        string? clientId,
        PortalOAuthNamedUserStep step,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return null;
        }

        var decision = await _clientBinding
            .CheckAsync(new PortalOAuthClientCheck(clientId, step), cancellationToken)
            .ConfigureAwait(false);
        return decision switch
        {
            PortalOAuthClientDecision.Allowed => null,
            PortalOAuthClientDecision.GrantNotAllowed => PortalOAuthTokenResult.Failure(
                "unauthorized_client", "This client is not authorized for this grant."),
            _ => PortalOAuthTokenResult.Failure("invalid_grant", "The client is no longer registered."),
        };
    }

    private async Task<PortalOAuthTokenResult> ExchangeRefreshTokenAsync(
        PortalOAuthTokenRequest request,
        string requestBinding,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return PortalOAuthTokenResult.Failure("invalid_request", "refresh_token is required.");
        }

        // RFC 6749 §6: confidential clients must authenticate before exchanging a refresh token.
        if (await AuthenticateConfidentialClientAsync(request.ClientId, request.ClientSecret, cancellationToken)
                .ConfigureAwait(false) is { } clientAuthFailure)
        {
            return clientAuthFailure;
        }

        // BH2-023/BH2-024 fix: the validation and the atomic consume are split into
        // two phases so that client_id binding failures do not silently destroy the
        // token, and so that only one concurrent caller can acquire the record under
        // refresh-token rotation.  The non-destructive read below is for validation
        // only; the atomic consume further down is the single authoritative gate.
        var rotate = _tokenOptions.OAuth2.RotateRefreshTokens;

        // Non-destructive read — does not remove the token.
        var record = await _store.GetRefreshTokenAsync(request.RefreshToken, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return PortalOAuthTokenResult.Failure("invalid_grant", "Refresh token is invalid or expired.");
        }

        // RFC 6749 §6: client_id binding check — performed before any destructive
        // operation so a mis-matched client_id does not consume the token.
        if (!string.IsNullOrWhiteSpace(record.ClientId))
        {
            if (string.IsNullOrWhiteSpace(request.ClientId))
            {
                return PortalOAuthTokenResult.Failure("invalid_grant", "client_id is required for this refresh token.");
            }

            if (!string.Equals(record.ClientId, request.ClientId, StringComparison.Ordinal))
            {
                return PortalOAuthTokenResult.Failure("invalid_grant", "Refresh token was issued to a different client.");
            }
        }

        if (await RefuseRegisteredClientAsync(record.ClientId, PortalOAuthNamedUserStep.Refresh, cancellationToken).ConfigureAwait(false) is { } refreshRefusal)
        {
            return refreshRefusal;
        }

        if (await IsRefreshRevokedAsync(record, cancellationToken).ConfigureAwait(false))
        {
            return PortalOAuthTokenResult.Failure("invalid_grant", "Refresh token has been revoked.");
        }

        var refreshInput = new RefreshExchangeInput(request, record, requestBinding);
        if (!rotate)
        {
            return await ExchangeNonRotatingRefreshAsync(refreshInput, cancellationToken)
                .ConfigureAwait(false);
        }

        return await ExchangeRotatingRefreshAsync(refreshInput, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PortalOAuthTokenResult> IssueAsync(
        PortalOAuthIssueContext issue,
        CancellationToken cancellationToken)
    {
        var now = TimeProvider.GetUtcNow();
        var principal = issue.Principal;
        // The IdP token is the backing credential. An already-expired source
        // must not mint a portal token or a 90-day refresh token.
        if (principal.Source?.ExpiresAt is { } sourceExpiresAt && sourceExpiresAt <= now)
        {
            return PortalOAuthTokenResult.Failure(
                "invalid_grant",
                "The identity provider credential has expired.");
        }

        var ttlMinutes = ResolveExpirationMinutes(issue.RequestedMinutes);
        var expiresAt = now.AddMinutes(ttlMinutes);
        if (principal.Source?.ExpiresAt is { } sourceExpiry && expiresAt > sourceExpiry)
        {
            expiresAt = sourceExpiry;
        }

        var issuance = await MintAccessTokenAsync(
            new PortalTokenIssueRequest(
                PrincipalId: principal.PrincipalId,
                DisplayName: principal.DisplayName,
                TenantId: principal.TenantId,
                Roles: principal.Roles,
                // Browser clients retain the redirect-origin binding. Native clients
                // use a bearer token because their HTTP stack has no browser Referer.
                ClientType: issue.ClientType,
                BindingValue: issue.RequestBinding,
                ExpiresAt: expiresAt,
                RolesRequireClaimsMappingEntitlement: principal.RolesRequireClaimsMappingEntitlement,
                TenantRequiresClaimsMappingEntitlement: principal.TenantRequiresClaimsMappingEntitlement,
                RolesWithoutClaimsMapping: principal.RolesWithoutClaimsMapping,
                Source: principal.Source)
            {
                RolesDependOnlyOnRoleClaimSelection = principal.RolesDependOnlyOnRoleClaimSelection,
                Username = principal.Username,
            },
            cancellationToken).ConfigureAwait(false);

        string? refreshToken = null;
        if (issue.IncludeRefreshToken)
        {
            var hasIdpRefresh = !string.IsNullOrWhiteSpace(issue.IdpRefreshToken)
                && !string.IsNullOrWhiteSpace(issue.ProviderKey);
            var refreshExpiresAt = issue.AbsoluteRefreshExpiresAt ?? now.Add(RefreshTokenLifetime);
            if (!hasIdpRefresh && principal.Source?.ExpiresAt is { } refreshSourceExpiry && refreshSourceExpiry < refreshExpiresAt)
            {
                refreshExpiresAt = refreshSourceExpiry;
            }

            if (refreshExpiresAt <= now)
            {
                return PortalOAuthTokenResult.Failure(
                    "invalid_grant",
                    "The refresh token has expired.");
            }

            refreshToken = await _store.CreateRefreshTokenAsync(
                new PortalOAuthRefreshToken
                {
                    ClientId = issue.ClientId,
                    Principal = principal,
                    ClientType = issue.ClientType,
                    BindingValue = issue.RequestBinding,
                    IssuedAt = now,
                    ExpiresAt = refreshExpiresAt,
                    ProviderKey = hasIdpRefresh ? issue.ProviderKey : null,
                    IdpRefreshToken = hasIdpRefresh ? issue.IdpRefreshToken : null,
                },
                cancellationToken).ConfigureAwait(false);
        }

        // GSR oauth2/token reports expires_in in SECONDS (generateToken reports
        // `expires` in milliseconds); we honor the per-endpoint convention.
        var expiresInSeconds = (long)Math.Max(0, (issuance.ExpiresAt - TimeProvider.GetUtcNow()).TotalSeconds);

        var effectiveUsername = !string.IsNullOrWhiteSpace(principal.Username)
            ? principal.Username
            : principal.PrincipalId;
        return PortalOAuthTokenResult.Success(issuance.Token, expiresInSeconds, refreshToken, username: effectiveUsername);
    }

    private async Task<bool> IsRefreshRevokedAsync(
        PortalOAuthRefreshToken token,
        CancellationToken cancellationToken)
    {
        if (await _store.IsPrincipalRefreshRevokedAsync(
                token.Principal.PrincipalId,
                token.IssuedAt,
                cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        var reference = token.Principal.Source?.Reference;
        return !string.IsNullOrWhiteSpace(reference)
            && await _store.IsPrincipalRefreshRevokedAsync(reference, token.IssuedAt, cancellationToken)
                .ConfigureAwait(false);
    }

    private async Task<PortalOAuthPrincipal?> RevalidatePrincipalAsync(
        PortalOAuthPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (_membershipSource is null)
        {
            return principal;
        }

        string? issuer = null;
        if (principal.Source?.Kind == PortalCredentialSourceKind.FederatedToken
            && principal.Source.Reference is { } reference)
        {
            var separator = reference.IndexOf('|');
            if (separator > 0)
            {
                issuer = reference[..separator];
            }
        }

        PrincipalMembership? membership;
        try
        {
            membership = await _membershipSource
                .ResolveMembershipAsync(principal.PrincipalId, issuer, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A membership-store failure must not re-mint the frozen roles.
            return null;
        }

        if (membership is null)
        {
            return principal;
        }

        if (!membership.IsActive)
        {
            return null;
        }

        var roles = membership.Roles
            .Where(static role => !string.IsNullOrWhiteSpace(role))
            .Select(static role => role.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new PortalOAuthPrincipal
        {
            PrincipalId = principal.PrincipalId,
            Username = principal.Username,
            DisplayName = principal.DisplayName,
            TenantId = principal.TenantId,
            Roles = roles,
            RolesRequireClaimsMappingEntitlement = false,
            RolesWithoutClaimsMapping = roles,
            TenantRequiresClaimsMappingEntitlement = principal.TenantRequiresClaimsMappingEntitlement,
            Source = principal.Source,
        };
    }

    private int ResolveExpirationMinutes(int? requested)
    {
        var defaultMinutes = _tokenOptions.DefaultExpirationMinutes > 0
            ? _tokenOptions.DefaultExpirationMinutes
            : PortalTokenAuthenticationOptions.DefaultExpirationMinutesValue;
        var maxMinutes = _tokenOptions.MaxExpirationMinutes > 0
            ? _tokenOptions.MaxExpirationMinutes
            : PortalTokenAuthenticationOptions.DefaultMaxExpirationMinutesValue;

        return requested is null
            ? Math.Min(defaultMinutes, maxMinutes)
            : Math.Min(requested.Value, maxMinutes);
    }

    private static bool IsNativeRedirect(string? redirectUri)
    {
        // The broker allowlists this redirect and the code exchange verifies exact
        // equality before reaching this decision. Never select bearer mode from an
        // unverified refresh request's redirect_uri or Referer header.
        return Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) &&
            (uri.IsLoopback || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps));
    }

    private static bool VerifyPkce(string? challenge, string? method, string? verifier)
    {
        if (string.IsNullOrWhiteSpace(challenge))
        {
            // No challenge was registered at authorize time. This branch is only
            // reachable when OAuth2.RequirePkce is disabled (the default-on hard
            // requirement rejects no-challenge codes before this call); in that
            // explicit opt-out there is nothing to verify.
            return true;
        }

        if (string.IsNullOrWhiteSpace(verifier))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(method) && !string.Equals(method, "S256", StringComparison.Ordinal))
        {
            return false;
        }

        // Enforce S256 only (OAuth 2.1 / RFC 9700 §4.8.2); plain PKCE is rejected.
        var computed = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(challenge),
            Encoding.UTF8.GetBytes(computed));
    }
}

internal sealed record PortalOAuthTokenRequest(
    string GrantType,
    string? Code,
    string? CodeVerifier,
    string? RedirectUri,
    string? ClientId,
    string? RefreshToken,
    bool IncludeRefreshToken,
    // client_credentials grant (ADR-0053): the client secret authenticates against
    // the Admin API-key store; scope may only narrow; ClientIp binds the token.
    string? ClientSecret = null,
    string? Scope = null,
    string? ClientIp = null);

internal sealed record PortalOAuthTokenResult(
    bool Succeeded,
    string? AccessToken,
    long ExpiresInSeconds,
    string? RefreshToken,
    string? Error,
    string? ErrorDescription,
    // Space-delimited scopes actually granted (RFC 6749 §5.1), set for the
    // first-class client_credentials grant. Null when no scope applies.
    string? Scope = null,
    string? Username = null)
{
    public static PortalOAuthTokenResult Success(string accessToken, long expiresInSeconds, string? refreshToken, string? scope = null, string? username = null)
        => new(true, accessToken, expiresInSeconds, refreshToken, null, null, scope, username);

    public static PortalOAuthTokenResult Failure(string error, string description)
        => new(false, null, 0, null, error, description);
}

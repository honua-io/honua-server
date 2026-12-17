// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Infrastructure.Authentication;

internal sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ApiKeyAuthenticationDependencies dependencies) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string ApiKeyHeader = AuthenticationChallenge.ApiKeyHeader;
    private const string AuthorizationHeader = "Authorization";
    private const string BasicSchemePrefix = "Basic ";
    private const string ApiKeySchemeName = "ApiKey";
    private const string AdminPasswordEnvVar = "HONUA_ADMIN_PASSWORD";
    private const string AuthFailureMessageKey = "AuthFailureMessage";
    private const string AdminAuthenticationNotConfigured = "Admin authentication not configured";
    private const string RequestNotPermittedMessage = "This API key is not permitted from this origin or network.";
    private const string SourceRefusedMessage = "Too many failed authentication attempts from this source";
    private static readonly AuthenticateResult RepeatedApiKeyFailure = AuthenticateResult.Fail("Multiple API key values were supplied.");
    private static readonly AuthenticateResult EmptyApiKeyFailure = AuthenticateResult.Fail("An empty API key was supplied.");
    private static readonly object SourceRefusedRetryAfterKey = new();
    private static readonly Guid DevelopmentBypassActorId = new("00000000-0000-0000-0000-000000000001");
    internal static readonly Guid BootstrapAdminActorId = new("00000000-0000-0000-0000-000000000002");

    private readonly ApiKeyAuthenticationDependencies _dependencies = dependencies ?? throw new ArgumentNullException(nameof(dependencies));
    private readonly ApiKeyAuthenticationOptions _authOptions = dependencies.Options;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (ScopedJobAuthentication.HasCandidate(Context))
        {
            return await Context.AuthenticateAsync(ScopedJobAuthentication.Scheme).ConfigureAwait(false);
        }

        // Check for development bypass modes
        if (IsDevelopmentBypassEnabled())
        {
            AuthenticationLog.DevelopmentBypassEnabled(Logger);
            return CreateSuccessfulAuthenticationResult(Scheme.Name, "dev-bypass", DevelopmentBypassActorId);
        }

        var result = await AuthenticatePresentedKeyAsync().ConfigureAwait(false);
        if (result.Failure is not null)
        {
            // Only a refusal of X-API-Key alone is left to an endpoint that judges that header itself.
            if (Request.Headers.ContainsKey(AuthorizationHeader))
            {
                ApiKeyAuthenticationFailure.MarkRefusedCredential(Context);
            }
            else
            {
                ApiKeyAuthenticationFailure.Mark(Context);
            }
        }

        return result;
    }

    private async Task<AuthenticateResult> AuthenticatePresentedKeyAsync()
    {
        var (providedApiKey, extractionFailure) = ReadPresentedApiKey();
        if (extractionFailure is not null)
        {
            return extractionFailure;
        }

        if (string.IsNullOrEmpty(providedApiKey))
        {
            AuthenticationLog.NoApiKeyFound(Logger, ApiKeyHeader);
            return AuthenticateResult.NoResult();
        }

        _dependencies.AttemptGate?.ReportUntrustedProxyIfPresent(Context);
        var validation = await ValidateApiKeyAsync(
            new ApiKeyPresentation(providedApiKey, Scheme.Name, ApiKeyRequestContext.From(Context)),
            _dependencies,
            Logger,
            Context.RequestAborted).ConfigureAwait(false);
        return ToAuthenticateResult(validation);
    }

    // The explicit header wins, then "Authorization: ApiKey"; Basic auth compatibility supplies the key otherwise.
    private (string? ApiKey, AuthenticateResult? Failure) ReadPresentedApiKey()
    {
        var explicitApiKeyCount = CountExplicitApiKeyHeaderValues();
        var authorizationApiKeyCount = CountAuthorizationApiKeyValues();
        // Repeated key values always fail closed and never grant access. Two values leave no single
        // credential to judge, and reading one would ignore the other.
        if (explicitApiKeyCount > 1 || authorizationApiKeyCount > 1)
        {
            return (null, RepeatedApiKeyFailure);
        }

        var headerApiKey = GetApiKeyFromHeader();
        // codeql[cs/user-controlled-bypass]: this branch only refuses; a blank key is a malformed credential, not an absent one.
        if (headerApiKey is null && Request.Headers.ContainsKey(ApiKeyHeader))
        {
            return (null, EmptyApiKeyFailure);
        }

        var authorizationApiKey = GetApiKeyFromAuthorizationScheme();
        // codeql[cs/user-controlled-bypass]: this branch only refuses; a blank ApiKey scheme value is a malformed credential, not an absent one.
        if (authorizationApiKey is null && authorizationApiKeyCount > 0)
        {
            return (null, EmptyApiKeyFailure);
        }
        // codeql[cs/user-controlled-bypass]: this branch only refuses; a different key in each header leaves
        // no single credential to judge, and reading one would ignore the other.
        if (headerApiKey is not null && authorizationApiKey is not null &&
            !string.Equals(headerApiKey.Trim(), authorizationApiKey, StringComparison.Ordinal))
        {
            return (null, RepeatedApiKeyFailure);
        }

        var providedApiKey = headerApiKey ?? authorizationApiKey;
        if (!string.IsNullOrEmpty(providedApiKey))
        {
            return (providedApiKey, null);
        }

        if (TryGetApiKeyFromBasicAuthorizationHeader(out providedApiKey, out var basicFailure))
        {
            return (providedApiKey, null);
        }

        if (string.IsNullOrEmpty(basicFailure))
        {
            return (null, null);
        }

        Context.Items[AuthFailureMessageKey] = basicFailure;
        return (null, AuthenticateResult.Fail(basicFailure));
    }

    private AuthenticateResult ToAuthenticateResult(ApiKeyValidation validation)
    {
        switch (validation.Rejection)
        {
            case ApiKeyRejection.None:
                return validation.Success!;
            case ApiKeyRejection.AdminPasswordNotConfigured:
                // The challenge stays generic: naming the setup gap or a key's network restriction would tell an anonymous caller about the install or confirm a key exists.
                AuthenticationLog.NoAdminPasswordConfigured(Logger, AdminPasswordEnvVar);
                return AuthenticateResult.Fail(AdminAuthenticationNotConfigured);
            case ApiKeyRejection.AdminPasswordUnavailable:
                return AuthenticateResult.Fail(AdminAuthenticationNotConfigured);
            case ApiKeyRejection.CredentialStoreUnavailable:
                return AuthenticateResult.Fail("credential store unavailable");
            case ApiKeyRejection.SourceRefused:
                Context.Items[SourceRefusedRetryAfterKey] = validation.RetryAfter;
                return AuthenticateResult.Fail(SourceRefusedMessage);
            case ApiKeyRejection.RequestNotPermitted:
                // Refusal already logged by ResolveStoredKey with the key id and restriction.
                return AuthenticateResult.Fail(RequestNotPermittedMessage);
            default:
                AuthenticationLog.InvalidApiKeyProvided(Logger);
                return AuthenticateResult.Fail("Invalid API key");
        }
    }

    // The GeoServices token transport shares this path so the same key yields the same principal, and a rejection is returned instead of logged so the caller reports it.
    // Valid managed API keys are verified before the source-IP lockout so failed attempts from a shared address cannot lock out legitimate 256-bit keys; unknown keys and the break-glass admin password remain gated by the lockout.
    internal static async Task<ApiKeyValidation> ValidateApiKeyAsync(
        ApiKeyPresentation presentation,
        ApiKeyAuthenticationDependencies dependencies,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        var lookup = await LookUpStoredKeyAsync(presentation, dependencies, logger, cancellationToken).ConfigureAwait(false);
        if (lookup.Validation is { Rejection: ApiKeyRejection.None } valid)
        {
            return valid;
        }

        if (dependencies.RefusalFor(presentation.Request?.ClientIp) is { } retryAfter)
        {
            return new ApiKeyValidation(null, ApiKeyRejection.SourceRefused, RetryAfter: retryAfter);
        }

        if (lookup.Validation is { } resolved)
        {
            return resolved;
        }

        var passwordValidation = await ValidateAdminPasswordAsync(
            new AdminPasswordAttempt(presentation.ApiKey, presentation.SchemeName, presentation.Request?.Client ?? default),
            dependencies, logger, cancellationToken).ConfigureAwait(false);
        return lookup.StoreUnavailable && passwordValidation.Rejection is ApiKeyRejection.AdminPasswordNotConfigured or ApiKeyRejection.InvalidKey
            ? new ApiKeyValidation(null, ApiKeyRejection.CredentialStoreUnavailable)
            : passwordValidation;
    }

    // Only the password comparison holds an in-flight slot: a managed-key hit never contends, so many valid keys can be checked at once from one source.
    internal static async Task<ApiKeyValidation> ValidateAdminPasswordAsync(
        AdminPasswordAttempt attempt,
        ApiKeyAuthenticationDependencies dependencies,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        using var tracked = dependencies.BeginAttempt(attempt.ClientIp, attempt.Password);
        if (tracked.RetryAfter is { } retryAfter)
        {
            return new ApiKeyValidation(null, ApiKeyRejection.SourceRefused, RetryAfter: retryAfter);
        }

        // Refused before the password is resolved or compared, so the answer says nothing about it; it
        // still counts as a failed attempt, as a wrong password would.
        var validation = AdminPasswordNetworkPolicy.Permits(dependencies.Options, attempt.Client.Reach)
            ? await CompareAdminPasswordAsync(attempt, dependencies, logger, cancellationToken).ConfigureAwait(false)
            : RefuseNetworkPassword(logger);
        if (validation.CountsAsFailure)
        {
            tracked.CountFailure();
        }

        return validation;
    }

    private static ApiKeyValidation RefuseNetworkPassword(ILogger logger)
    {
        AuthenticationLog.AdminPasswordRefusedOnNetworkPath(logger);
        return new ApiKeyValidation(null, ApiKeyRejection.InvalidKey, CountsAsFailure: true);
    }

    private static async Task<StoredKeyLookup> LookUpStoredKeyAsync(
        ApiKeyPresentation presentation,
        ApiKeyAuthenticationDependencies dependencies,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (dependencies.AdminApiKeyStore is not { } store)
        {
            return new StoredKeyLookup(null, StoreUnavailable: false);
        }

        try
        {
            var storedKey = await store.ValidateAsync(presentation.ApiKey, cancellationToken);
            return new StoredKeyLookup(storedKey is null ? null : ResolveStoredKey(storedKey.Record, presentation, logger), StoreUnavailable: false);
        }
        catch (Exception ex) when (CredentialStoreFault.IsUnavailable(ex))
        {
            // Fall through to the HONUA_ADMIN_PASSWORD break-glass comparison instead of an
            // unhandled 500.
            AuthenticationLog.AdminApiKeyStoreUnavailable(logger, ex);
            return new StoredKeyLookup(null, StoreUnavailable: true);
        }
    }

    private static ApiKeyValidation ResolveStoredKey(AdminApiKeyRecord record, ApiKeyPresentation presentation, ILogger logger)
    {
        var violation = ApiKeyRequestRestrictions.Evaluate(record, presentation.Request);
        if (violation != ApiKeyRestrictionViolation.None)
        {
            AuthenticationLog.ApiKeyRequestRestrictionRefused(logger, record.Id, violation);
            return new ApiKeyValidation(null, ApiKeyRejection.RequestNotPermitted);
        }

        AuthenticationLog.ApiKeyAuthenticationSuccessful(logger);
        var result = CreateSuccessfulAuthenticationResult(
            presentation.SchemeName, "admin-api-key", record.Id, record.Name, record.Permissions);
        if (result.Properties is { } properties)
        {
            properties.ExpiresUtc = record.ExpiresAt;
        }

        return new ApiKeyValidation(result, ApiKeyRejection.None);
    }

    private static async Task<ApiKeyValidation> CompareAdminPasswordAsync(
        AdminPasswordAttempt attempt,
        ApiKeyAuthenticationDependencies dependencies,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Get configured admin password
        string? configuredPassword;
        try
        {
            configuredPassword = await ResolveAdminPasswordAsync(dependencies, cancellationToken);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional: secret resolution can fan out to heterogeneous cloud SDKs (AWS
            // Secrets Manager, Azure Key Vault, etc.) with provider-specific exception types;
            // this boundary must fail the request safely rather than crash, and it already logs.
            AuthenticationLog.AdminPasswordResolutionFailed(logger, ex);
            return new ApiKeyValidation(null, ApiKeyRejection.AdminPasswordUnavailable);
        }
        if (string.IsNullOrEmpty(configuredPassword))
        {
            return new ApiKeyValidation(
                null,
                ApiKeyRejection.AdminPasswordNotConfigured);
        }

        // Perform constant-time comparison to prevent timing attacks
        if (!IsApiKeyValid(attempt.Password, configuredPassword))
        {
            return new ApiKeyValidation(null, ApiKeyRejection.InvalidKey, CountsAsFailure: true);
        }

        AuthenticationLog.ApiKeyAuthenticationSuccessful(logger);
        return new ApiKeyValidation(
            CreateSuccessfulAuthenticationResult(attempt.SchemeName, "admin", BootstrapAdminActorId),
            ApiKeyRejection.None);
    }

    private string? GetApiKeyFromHeader()
    {
        if (!Request.Headers.TryGetValue(ApiKeyHeader, out StringValues apiKeyValues))
        {
            return null;
        }

        var providedApiKey = apiKeyValues.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(providedApiKey))
        {
            AuthenticationLog.EmptyApiKeyProvided(Logger, ApiKeyHeader);
            return null;
        }

        return providedApiKey;
    }

    private int CountExplicitApiKeyHeaderValues()
    {
        if (!Request.Headers.TryGetValue(ApiKeyHeader, out var values))
        {
            return 0;
        }

        var count = 0;
        foreach (var _ in values)
        {
            count++;
        }

        return count;
    }

    private int CountAuthorizationApiKeyValues()
    {
        var count = 0;
        foreach (var value in Request.Headers[AuthorizationHeader])
        {
            if (value is not null && ApiKeyAuthenticationFailure.IsAuthorizationApiKeyScheme(value))
            {
                count++;
            }
        }

        return count;
    }

    // Clients that can set only the Authorization header (a Prometheus Operator ServiceMonitor)
    // send the key under the ApiKey scheme named in the challenge. It follows the same transport
    // rules as X-API-Key. A Bearer value is never read as a key.
    private string? GetApiKeyFromAuthorizationScheme()
    {
        var authorization = Request.Headers[AuthorizationHeader]
            .Select(static value => value?.TrimStart())
            .FirstOrDefault(static value => value is not null && ApiKeyAuthenticationFailure.IsAuthorizationApiKeyScheme(value));
        if (authorization is null)
        {
            return null;
        }

        var providedApiKey = authorization[ApiKeySchemeName.Length..].Trim();
        if (providedApiKey.Length == 0)
        {
            AuthenticationLog.EmptyApiKeyProvided(Logger, AuthorizationHeader);
            return null;
        }

        return providedApiKey;
    }

    private bool TryGetApiKeyFromBasicAuthorizationHeader(out string? apiKey, out string? failureMessage)
    {
        apiKey = null;
        failureMessage = null;

        if (!_authOptions.EnableBasicAuthCompatibility)
        {
            return false;
        }

        if (!Request.Headers.TryGetValue(AuthorizationHeader, out var authHeaderValues))
        {
            return false;
        }

        var authorization = authHeaderValues.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authorization) ||
            !authorization.StartsWith(BasicSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // codeql[cs/user-controlled-bypass]: the transport check uses Request.IsHttps, which
        // reflects the real connection scheme (forwarded values are honored only after the
        // trusted-proxy ForwardedHeaders middleware), so it is not attacker-controllable;
        // this branch is the secure path that REJECTS Basic auth over non-HTTPS transport.
        if (_authOptions.RequireHttpsForBasicAuth && !IsHttpsRequest())
        {
            AuthenticationLog.BasicAuthRejectedInsecureTransport(Logger);
            failureMessage = "HTTP Basic authentication compatibility requires HTTPS.";
            return false;
        }

        var encoded = authorization[BasicSchemePrefix.Length..].Trim();
        if (string.IsNullOrWhiteSpace(encoded))
        {
            AuthenticationLog.InvalidBasicAuthorizationHeader(Logger);
            failureMessage = "Invalid HTTP Basic authorization header.";
            return false;
        }

        byte[] decodedBytes;
        try
        {
            decodedBytes = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            AuthenticationLog.InvalidBasicAuthorizationHeader(Logger);
            failureMessage = "Invalid HTTP Basic authorization header.";
            return false;
        }

        var decoded = Encoding.UTF8.GetString(decodedBytes);
        var separatorIndex = decoded.IndexOf(':');
        if (separatorIndex < 0 || separatorIndex == decoded.Length - 1)
        {
            AuthenticationLog.InvalidBasicAuthorizationHeader(Logger);
            failureMessage = "Invalid HTTP Basic authorization header.";
            return false;
        }

        var password = decoded[(separatorIndex + 1)..];
        if (string.IsNullOrWhiteSpace(password))
        {
            AuthenticationLog.InvalidBasicAuthorizationHeader(Logger);
            failureMessage = "Invalid HTTP Basic authorization header.";
            return false;
        }

        AuthenticationLog.BasicAuthCompatibilityUsed(Logger);
        apiKey = password;
        return true;
    }

    private bool IsHttpsRequest()
    {
        // Request.IsHttps reflects direct TLS and trusted forwarded HTTPS once ForwardedHeaders middleware has run.
        return Request.IsHttps;
    }

    private bool IsDevelopmentBypassEnabled()
    {
        // SECURITY: Never allow bypass in production or any non-Test environment.
        // We rely on the environment name captured at startup via
        // builder.Environment.EnvironmentName (immutable options binding). Reading
        // the live process env var was a footgun: ASP.NET hosting can configure
        // its environment via UseEnvironment(...) without touching the OS env,
        // so a process-env read would disagree with the captured option in tests.
        var startupEnvironment = _authOptions.EnvironmentName;
        if (string.Equals(startupEnvironment, "Production", StringComparison.OrdinalIgnoreCase))
        {
            // Normal Production requests are not bypass attempts. Warn only
            // when the operator has explicitly configured the bypass opt-in.
            if (string.Equals(_authOptions.DevAuthBypass, "true", StringComparison.OrdinalIgnoreCase))
            {
                AuthenticationLog.DevelopmentBypassBlockedInProduction(Logger);
            }

            return false;
        }

        if (!IsAllowedBypassEnvironment(startupEnvironment))
        {
            // Staging, QA, custom envs, anything other than Test/Development must fall through.
            return false;
        }

        // Belt-and-braces: the captured IsTestMode flag must also agree.
        if (!_authOptions.IsTestMode)
        {
            return false;
        }

        // Require the explicit opt-in token AND the operator acknowledgement.
        if (!string.Equals(_authOptions.DevAuthBypass, "true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(_authOptions.DevAuthBypassAcknowledged, "true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        AuthenticationLog.DevelopmentBypassEnabled(Logger);
        return true;
    }

    private static bool IsAllowedBypassEnvironment(string? environmentName)
    {
        // Only "Test" is allowed. Development is not honored so developers exercise the same API-key path as production.
        return string.Equals(environmentName, "Test", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsApiKeyValid(string providedKey, string configuredKey)
    {
        byte[] providedBytes = Encoding.UTF8.GetBytes(providedKey);
        byte[] configuredBytes = Encoding.UTF8.GetBytes(configuredKey);

        var maxLength = Math.Max(providedBytes.Length, configuredBytes.Length);
        byte[]? providedRental = null;
        byte[]? configuredRental = null;
        Span<byte> paddedProvided = maxLength <= 256
            ? stackalloc byte[maxLength]
            : (providedRental = ArrayPool<byte>.Shared.Rent(maxLength)).AsSpan(0, maxLength);
        Span<byte> paddedConfigured = maxLength <= 256
            ? stackalloc byte[maxLength]
            : (configuredRental = ArrayPool<byte>.Shared.Rent(maxLength)).AsSpan(0, maxLength);

        paddedProvided.Clear();
        paddedConfigured.Clear();

        providedBytes.CopyTo(paddedProvided);
        configuredBytes.CopyTo(paddedConfigured);

        var matches = CryptographicOperations.FixedTimeEquals(paddedProvided, paddedConfigured);

        CryptographicOperations.ZeroMemory(paddedProvided);
        CryptographicOperations.ZeroMemory(paddedConfigured);

        if (providedRental != null)
        {
            ArrayPool<byte>.Shared.Return(providedRental, clearArray: false);
        }

        if (configuredRental != null)
        {
            ArrayPool<byte>.Shared.Return(configuredRental, clearArray: false);
        }

        return matches && providedBytes.Length == configuredBytes.Length;
    }

    private static AuthenticateResult CreateSuccessfulAuthenticationResult(
        string schemeName,
        string authenticationType,
        Guid? apiKeyId = null,
        string? apiKeyName = null,
        IReadOnlyList<string>? permissions = null)
    {
        // A layer-scoped write key's write authority is enforced by the shared
        // ServiceDataEditorAuthorization pipeline against the scope claims below.
        var role = ApiKeyRole.For(permissions);
        List<Claim> claims;
        if (string.Equals(role, LayerScopedWriteKey.Role, StringComparison.Ordinal))
        {
            claims =
            [
                new Claim(ClaimTypes.Name, apiKeyName ?? "layer-write-key"),
                new Claim(ClaimTypes.Role, LayerScopedWriteKey.Role),
                .. LayerScopedWriteKey.AuthorityMarkerClaims(),
            ];
        }
        else if (string.Equals(role, AdminApiKeyPermission.ApprovedOperationRole, StringComparison.Ordinal))
        {
            // Only persisted server-minted grants can supply this binding. Never
            // promote the caller-controlled tenant header into authenticated claims.
            var tenantBindings = permissions!
                .Where(permission => permission.StartsWith(AdminApiKeyPermission.ApprovedOperationTenantGrantPrefix, StringComparison.Ordinal))
                .Select(permission => permission[AdminApiKeyPermission.ApprovedOperationTenantGrantPrefix.Length..])
                .ToArray();
            if (tenantBindings.Length != 1)
            {
                return AuthenticateResult.Fail("Approved operation credential has no unambiguous tenant binding.");
            }

            var tenantClaim = new Claim(AdminApiKeyPermission.ApprovedOperationTenantClaim, tenantBindings[0]);
            // This binding comes from the persisted server-minted credential, including
            // an explicit empty binding. Preserve it through OIDC claim sanitization.
            tenantClaim.Properties[CanonicalSecurityActor.FrameworkOwnedClaimProperty] = bool.TrueString;
            claims =
            [
                new Claim(ClaimTypes.Name, apiKeyName ?? "approved-operation"),
                new Claim(ClaimTypes.Role, AdminApiKeyPermission.ApprovedOperationRole),
                tenantClaim,
                new Claim("auth_type", authenticationType),
            ];
        }
        else if (string.Equals(role, ApiKeyRole.FullAdmin, StringComparison.Ordinal))
        {
            claims =
            [
                new Claim(ClaimTypes.Name, "admin"),
                new Claim(ClaimTypes.Role, ApiKeyRole.FullAdmin),
                new Claim("auth_type", authenticationType),
            ];
        }
        else if (string.Equals(role, AdminApiKeyPermission.ScopedAdminRole, StringComparison.Ordinal))
        {
            claims =
            [
                new Claim(ClaimTypes.Name, apiKeyName ?? "scoped-admin-key"),
                new Claim(ClaimTypes.Role, AdminApiKeyPermission.ScopedAdminRole),
                new Claim("auth_type", authenticationType),
            ];
        }
        else
        {
            // Genuinely scoped, non-admin, non-write key: authenticated but NOT an
            // admin. It carries only its scoped "permission" claims (added below) and
            // is denied any endpoint guarded by the admin role.
            claims =
            [
                new Claim(ClaimTypes.Name, apiKeyName ?? "scoped-api-key"),
                new Claim(ClaimTypes.Role, LayerScopedWriteKey.ScopedKeyRole),
                new Claim("auth_type", authenticationType),
            ];
        }

        claims.AddRange(LayerScopedWriteKey.KeyClaims(apiKeyId?.ToString("D"), apiKeyName, permissions));

        var identity = new ClaimsIdentity(claims, schemeName);

        // Every authority claim above comes from the persisted key record (or the bootstrap
        // password / dev-bypass branches), so mark them framework-owned: shared claim
        // sanitization keeps stamped copies and drops any that arrived in a token.
        CanonicalSecurityActor.StampAuthorityClaims(identity);

        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, schemeName);

        return AuthenticateResult.Success(ticket);
    }

    private static async Task<string?> ResolveAdminPasswordAsync(
        ApiKeyAuthenticationDependencies dependencies,
        CancellationToken cancellationToken)
    {
        var configuredPassword = dependencies.Options.AdminPassword;
        if (string.IsNullOrWhiteSpace(configuredPassword))
        {
            return null;
        }

        var resolvedPassword = configuredPassword;
        if (dependencies.SecretResolver is { } secretResolver)
        {
            var canResolve = await secretResolver.CanResolveSecretAsync(configuredPassword, cancellationToken);
            if (canResolve)
            {
                resolvedPassword = await secretResolver.ResolveConnectionStringAsync(configuredPassword, cancellationToken);
            }
        }

        AdminPasswordValidation.ValidateForEnvironment(resolvedPassword, dependencies.Options.EnvironmentName);
        return resolvedPassword;
    }

    // A merged endpoint policy forbids or challenges every scheme in turn; another scheme
    // (for example client certificates) may already have written the response.
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        if (Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        if (Context.Items[SourceRefusedRetryAfterKey] is TimeSpan retryAfter)
        {
            return TooManyAttemptsResponse.Create(Context, retryAfter).ExecuteAsync(Context);
        }

        AuthenticationChallenge.AppendCredentialChallenges(Context, _authOptions);

        // Check if there's a specific failure message from authentication
        string? failureMessage = Context.Items[AuthFailureMessageKey] as string;
        bool devBypassEnabled = IsDevelopmentBypassEnabled();
        var detail = !string.IsNullOrEmpty(failureMessage)
            ? failureMessage
            : devBypassEnabled
                ? "API key required. Development bypass is enabled but this request still requires authentication."
                : "API key required. Provide a valid API key in the X-API-Key header.";

        return StandardErrorResponseFormatter.WriteErrorAsync(
            Context,
            StandardErrorResponse.Unauthorized(detail));
    }
}

internal enum ApiKeyRejection
{
    None,

    InvalidKey,

    AdminPasswordNotConfigured,

    AdminPasswordUnavailable,

    // A store outage together with a bootstrap mismatch fails the request; it is neither an invalid key nor an unhandled error.
    CredentialStoreUnavailable,

    // A valid key is still refused when its referrer or IP restriction misses the request.
    RequestNotPermitted,

    // The client address is refused after repeated failures; no credential was compared.
    SourceRefused,
}

// A null request has no origin, referrer or client address: a key with referrer or IP restrictions fails closed and the attempt is not counted.
internal readonly record struct ApiKeyPresentation(string ApiKey, string SchemeName, ApiKeyRequestContext? Request);

internal readonly record struct StoredKeyLookup(ApiKeyValidation? Validation, bool StoreUnavailable);

internal readonly record struct ApiKeyValidation(
    AuthenticateResult? Success,
    ApiKeyRejection Rejection,
    TimeSpan? RetryAfter = null,
    bool CountsAsFailure = false);

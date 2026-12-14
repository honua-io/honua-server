// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Honua.Infrastructure.Authentication.ClientCertificates;

namespace Honua.Infrastructure.Authentication;

public static partial class OidcAuthenticationExtensions
{
    private static readonly string[] GoogleIssuers = { "https://accounts.google.com" };

    internal static readonly string[] AsymmetricJwtAlgorithms =
    [
        SecurityAlgorithms.RsaSha256,
        SecurityAlgorithms.RsaSha384,
        SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256,
        SecurityAlgorithms.RsaSsaPssSha384,
        SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256,
        SecurityAlgorithms.EcdsaSha384,
        SecurityAlgorithms.EcdsaSha512,
    ];

    internal static readonly string[] SymmetricJwtAlgorithms =
    [
        SecurityAlgorithms.HmacSha256,
        SecurityAlgorithms.HmacSha384,
        SecurityAlgorithms.HmacSha512,
    ];

    internal static string[] ResolveAllowedJwtAlgorithms(string? staticSigningKey) =>
        string.IsNullOrWhiteSpace(staticSigningKey)
            ? AsymmetricJwtAlgorithms
            : SymmetricJwtAlgorithms;

    public const string AzureAdScheme = "AzureAd";

    public const string GoogleScheme = "Google";

    public const string OidcScheme = "Oidc";

    public const string OktaScheme = "Okta";

    public const string Auth0Scheme = "Auth0";

    public const string JwtBearerScheme = JwtBearerDefaults.AuthenticationScheme;

    public const string CompositeScheme = "Composite";

    public const string AdminSessionScheme = "AdminSession";

    public const string OperatorBearerScheme = "OperatorBearer";

    // ConfigurationBinder appends to initialized arrays. Explicit deployment values
    // replace those defaults in every registration path; absent values retain them.
    internal static void BindOptions(IConfiguration section, OidcAuthenticationOptions options)
    {
        section.Bind(options);
        ReplaceConfiguredArrays(section, options);
    }

    internal static void ReplaceConfiguredArrays(IConfiguration section, OidcAuthenticationOptions options)
    {
        var roles = section.GetSection(nameof(OidcAuthenticationOptions.AdminRoles));
        if (roles.Exists())
        {
            options.AdminRoles = roles.Get<string[]>() ?? [];
        }

        var scopes = section.GetSection("Generic:Scopes");
        if (options.Generic is not null && scopes.Exists())
        {
            options.Generic.Scopes = scopes.Get<string[]>() ?? [];
        }
    }

    public static IServiceCollection AddOidcAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var oidcOptions = new OidcAuthenticationOptions();
        BindOptions(configuration.GetSection(OidcAuthenticationOptions.SectionName), oidcOptions);

        // Operator bearers and browser sessions are available independently of external OIDC.
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, OperatorBearerAuthenticationHandler>(
                OperatorBearerScheme,
                static _ => { });

        if (oidcOptions.Enabled)
        {
            ResolveOidcSecrets(oidcOptions);
        }

        // Disable automatic claim type mapping to preserve original claim names
        JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();

        var authBuilder = services.AddAuthentication(options =>
        {
            // Use a policy scheme that selects between API key and JWT Bearer
            options.DefaultScheme = CompositeScheme;
            options.DefaultChallengeScheme = CompositeScheme;
        });

        authBuilder.AddScheme<AuthenticationSchemeOptions, AdminAuthSessionAuthenticationHandler>(
            AdminSessionScheme,
            static _ => { });

        // Add JWT Bearer authentication for API access
        if (oidcOptions.Enabled && HasAnyProviderEnabled(oidcOptions))
        {
            ConfigureJwtBearerAuthentication(authBuilder, oidcOptions, configuration);
        }

        // Configure Azure AD if enabled
        if (oidcOptions.Enabled && oidcOptions.AzureAd?.IsValid == true)
        {
            ConfigureAzureAdAuthentication(authBuilder, oidcOptions.AzureAd, oidcOptions);
            ConfigureOpenIdConnectBackchannel(authBuilder, AzureAdScheme);
        }

        // Configure Google if enabled
        if (oidcOptions.Enabled && oidcOptions.Google?.IsValid == true)
        {
            ConfigureGoogleAuthentication(authBuilder, oidcOptions.Google, oidcOptions);
            ConfigureOpenIdConnectBackchannel(authBuilder, GoogleScheme);
        }

        // Configure generic OIDC if enabled
        if (oidcOptions.Enabled && oidcOptions.Generic?.IsValid == true)
        {
            ConfigureGenericOidcAuthentication(authBuilder, oidcOptions.Generic, oidcOptions);
            ConfigureOpenIdConnectBackchannel(authBuilder, OidcScheme);
        }

        // Configure Okta if enabled
        if (oidcOptions.Enabled && oidcOptions.Okta?.IsValid == true)
        {
            ConfigureOktaAuthentication(authBuilder, oidcOptions.Okta, oidcOptions);
            ConfigureOpenIdConnectBackchannel(authBuilder, OktaScheme);
        }

        // Configure Auth0 if enabled
        if (oidcOptions.Enabled && oidcOptions.Auth0?.IsValid == true)
        {
            ConfigureAuth0Authentication(authBuilder, oidcOptions.Auth0, oidcOptions);
            ConfigureOpenIdConnectBackchannel(authBuilder, Auth0Scheme);
        }

        // Auto-populate AdditionalRoleClaimTypes from provider config on the DI-bound instance
        services.PostConfigure<OidcAuthenticationOptions>(PopulateAdditionalRoleClaimTypes);

        // Resolve env:VARNAME secret references on the DI-bound instance too. The local
        // copy above only configures the authentication handlers; consumers that inject
        // IOptions<OidcAuthenticationOptions> (e.g. the portal OAuth broker's IdP code
        // exchange) would otherwise send the literal "env:VARNAME" as the client secret.
        // ResolveOidcSecrets is idempotent (resolved values no longer carry the prefix).
        services.PostConfigure<OidcAuthenticationOptions>(options =>
        {
            if (options.Enabled)
            {
                ResolveOidcSecrets(options);
            }
        });

        // Add composite policy scheme that handles both API key and JWT Bearer
        authBuilder.AddPolicyScheme(CompositeScheme, "API Key or JWT Bearer", options =>
        {
            options.ForwardDefaultSelector = context =>
            {
                if (ScopedJobAuthentication.HasCandidate(context))
                {
                    return ScopedJobAuthentication.Scheme;
                }

                // Check for Authorization header with Bearer token (including bare/leading-whitespace/conflicting forms)
                var bearer = ApiKeyAuthenticationFailure.InspectAuthorizationBearerHeaders(context.Request.Headers.Authorization);
                if (bearer.HasBearer)
                {
                    // Honua-issued operator bearers are routed to their own
                    // validator before the OIDC JWT scheme: they are signed with the
                    // operator-bearer key, not the IdP key, so the JWT scheme would
                    // reject them. Issuer match is a routing hint only; trust is
                    // established by OperatorBearerAuthenticationHandler.
                    if (!bearer.HasMalformed && !bearer.HasConflict && bearer.Token is not null)
                    {
                        var operatorBearer = context.RequestServices.GetService<OperatorBearerTokenService>();
                        if (operatorBearer is not null &&
                            operatorBearer.IsOperatorBearerCandidate(bearer.Token))
                        {
                            return OperatorBearerScheme;
                        }
                    }

                    var currentOptions = context.RequestServices
                        .GetRequiredService<IOptions<OidcAuthenticationOptions>>()
                        .Value;
                    if (currentOptions.Enabled && HasAnyProviderEnabled(currentOptions))
                    {
                        return JwtBearerScheme;
                    }
                }

                // Explicit credentials must be validated independently of an ambient browser session.
                var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
                if (context.Request.Headers.ContainsKey("X-API-Key") || !string.IsNullOrEmpty(authHeader))
                {
                    return AuthenticationExtensions.ApiKeyScheme;
                }

                if (context.Request.Cookies.ContainsKey(AdminAuthSessionStore.AuthSessionCookieName))
                {
                    return AdminSessionScheme;
                }

                // The client-certificate scheme is only registered (and only a valid
                // forward target) when the security.mtls experimental capability is enabled.
                // Routing to it while the flag is off would throw (no handler registered for
                // the scheme), so the capability flag is checked before Mode/certificate
                // presence even though it changes the branch's meaning: a caller presenting a
                // certificate while the capability is off falls through to API-key auth below.
                var mtlsCapabilityEnabled = (context.RequestServices
                    .GetService<IOptions<CapabilityFlagOptions>>()?
                    .Value ?? new CapabilityFlagOptions())
                    .IsExperimentalEnabled(ClientCertificateAuthenticationDefaults.CapabilityId);
                var clientCertificateOptions = mtlsCapabilityEnabled
                    ? context.RequestServices
                        .GetService<IOptions<ClientCertificateAuthenticationOptions>>()?
                        .Value
                    : null;
                if (clientCertificateOptions is not null &&
                    clientCertificateOptions.Mode != ClientCertificateAuthenticationMode.Disabled &&
                    (context.Connection.ClientCertificate is not null ||
                     (clientCertificateOptions.ForwardedCertificate.Enabled &&
                      context.Request.Headers.ContainsKey(clientCertificateOptions.ForwardedCertificate.HeaderName))))
                {
                    return ClientCertificateAuthenticationDefaults.AuthenticationScheme;
                }

                // Fall back to API key authentication
                return AuthenticationExtensions.ApiKeyScheme;
            };
        });

        services.AddScoped<IClaimsTransformation, OidcClaimsTransformation>();
        services.TryAddSingleton<OwnerIdentityScope>();
        services.TryAddSingleton<ITokenReplayStore, InMemoryTokenReplayStore>();

        return services;
    }

    public static IServiceCollection AddOidcAuthorization(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var oidcOptions = new OidcAuthenticationOptions();
        BindOptions(configuration.GetSection(OidcAuthenticationOptions.SectionName), oidcOptions);

        // Update the admin policy to accept composite OIDC/JWT/session and
        // client-certificate principals with admin roles.
        services.PostConfigure<Microsoft.AspNetCore.Authorization.AuthorizationOptions>(authzOptions =>
        {
            var schemes = BuildSchemes(
                ClientCertificateAuthenticationExtensions.IsMtlsCapabilityEnabled(configuration));
            var adminRoles = BuildRoleSet(
                oidcOptions.AdminRoles,
                "admin",
                "administrator",
                "Administrator",
                AdminApiKeyPermission.ApprovedOperationRole,
                AdminApiKeyPermission.ScopedAdminRole);

            UpdateRolePolicy(
                authzOptions,
                AuthenticationExtensions.AdminPolicy,
                adminRoles,
                schemes);

            UpdateRolePolicy(
                authzOptions,
                AuthenticationExtensions.AdminPolicyAlias,
                adminRoles,
                schemes);

            UpdateAdminApprovePolicy(authzOptions, adminRoles, schemes);

            UpdateRolePolicy(
                authzOptions,
                AuthenticationExtensions.TemporalHistoryReadPolicy,
                adminRoles,
                schemes);

            UpdateRolePolicy(
                authzOptions,
                AuthenticationExtensions.TemporalDiffReadPolicy,
                adminRoles,
                schemes);

            UpdateRolePolicy(
                authzOptions,
                AuthenticationExtensions.TemporalRollbackExecutePolicy,
                adminRoles,
                schemes);

            // OpsRead stays an ops:read policy. UpdateRolePolicy would replace
            // OpsReadRequirement with an admin-role assertion.
            UpdateOpsReadPolicy(authzOptions, schemes);
            UpdateRolePolicy(authzOptions, AuthenticationExtensions.ConformanceMutatePolicy, adminRoles, schemes);
        });

        return services;
    }

    private static List<string> BuildSchemes(bool mtlsCapabilityEnabled)
    {
        // Admin APIs authenticate through the composite scheme. Interactive provider
        // schemes are used by backend-assisted login endpoints; adding them to API
        // authorization policies makes failed bearer-token requests perform OIDC
        // metadata discovery during challenge handling.
        var schemes = new List<string>
        {
            CompositeScheme,
            // Console-consumable operator bearer: admin policies must accept
            // a principal projected from a forwardable operator bearer so it resolves
            // to the same RBAC as the cookie session it was issued from.
            OperatorBearerScheme
        };

        // The client-certificate scheme is only registered when the security.mtls
        // experimental capability is enabled; adding an unregistered scheme name to a
        // policy throws at authorization time, so it must be conditional here too.
        if (mtlsCapabilityEnabled)
        {
            schemes.Add(ClientCertificateAuthenticationDefaults.AuthenticationScheme);
        }

        return schemes;
    }

    private static HashSet<string> BuildRoleSet(IEnumerable<string> roles, params string[] additionalRoles)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var role in roles.Where(role => !string.IsNullOrWhiteSpace(role)))
        {
            set.Add(role.Trim());
        }

        foreach (var role in additionalRoles.Where(role => !string.IsNullOrWhiteSpace(role)))
        {
            set.Add(role.Trim());
        }

        return set;
    }

    private static void UpdateRolePolicy(
        Microsoft.AspNetCore.Authorization.AuthorizationOptions authzOptions,
        string policyName,
        IReadOnlyCollection<string> roles,
        IReadOnlyCollection<string> schemes)
    {
        var existingPolicy = authzOptions.GetPolicy(policyName);
        if (existingPolicy == null)
        {
            return;
        }

        authzOptions.AddPolicy(policyName, policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => roles.Any(role => context.User.IsInRole(role)));
            // Preserve scoped API-key permission enforcement when the policy is
            // rebuilt for OIDC. Without this requirement a scoped admin key (e.g.
            // admin:read or admin:read + admin:approve) — which the API-key handler
            // stamps with the admin role — would satisfy the role assertion alone and
            // regain full mutating authority whenever Oidc:Enabled=true. OIDC, session,
            // operator-bearer, and client-certificate admins carry no "permission"
            // claims and are treated as full admin by the requirement, so they are
            // unaffected.
            policy.AddRequirements(new AdminPermissionRequirement());

            foreach (var scheme in schemes)
            {
                policy.AuthenticationSchemes.Add(scheme);
            }
        });
    }

    private static void UpdateOpsReadPolicy(
        Microsoft.AspNetCore.Authorization.AuthorizationOptions authzOptions,
        IReadOnlyCollection<string> schemes)
    {
        if (authzOptions.GetPolicy(AuthenticationExtensions.OpsReadPolicy) == null)
        {
            return;
        }

        authzOptions.AddPolicy(AuthenticationExtensions.OpsReadPolicy, policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.AddRequirements(new OpsReadRequirement());

            foreach (var scheme in schemes)
            {
                policy.AuthenticationSchemes.Add(scheme);
            }
        });
    }

    private static void UpdateAdminApprovePolicy(
        Microsoft.AspNetCore.Authorization.AuthorizationOptions authzOptions,
        IReadOnlyCollection<string> roles,
        IReadOnlyCollection<string> schemes)
    {
        if (authzOptions.GetPolicy(AuthenticationExtensions.AdminApprovePolicy) == null)
        {
            return;
        }

        authzOptions.AddPolicy(AuthenticationExtensions.AdminApprovePolicy, policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => roles.Any(role => context.User.IsInRole(role)));
            policy.AddRequirements(new AdminApproveRequirement());

            foreach (var scheme in schemes)
            {
                policy.AuthenticationSchemes.Add(scheme);
            }
        });
    }

    // Interactive sign-in exists only when OIDC is on and at least one provider is fully configured;
    // the start-up validators use the same test as scheme registration.
    internal static bool HasUsableSignInProvider(OidcAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Enabled && HasAnyProviderEnabled(options);
    }

    private static bool HasAnyProviderEnabled(OidcAuthenticationOptions options)
    {
        return options.AzureAd?.IsValid == true ||
               options.Google?.IsValid == true ||
               options.Generic?.IsValid == true ||
               options.Okta?.IsValid == true ||
               options.Auth0?.IsValid == true;
    }

    private static void ConfigureJwtBearerAuthentication(
        AuthenticationBuilder builder,
        OidcAuthenticationOptions oidcOptions,
        IConfiguration configuration)
    {
        var staticSigningKey = oidcOptions.TokenValidation.SymmetricSigningKey;
        var discoveryAuthorities = string.IsNullOrWhiteSpace(staticSigningKey)
            ? CollectDiscoveryAuthorities(oidcOptions)
            : [];

        builder.AddJwtBearer(JwtBearerScheme, options =>
        {
            // Configure claim mapping on the bearer handler itself. Current ASP.NET Core uses a
            // JsonWebTokenHandler by default, so clearing JwtSecurityTokenHandler's process-wide
            // legacy map above does not preserve short OIDC claim names such as `amr` here.
            options.MapInboundClaims = false;

            // Configure token validation parameters
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = oidcOptions.TokenValidation.ValidateIssuer,
                ValidateAudience = oidcOptions.TokenValidation.ValidateAudience,
                ValidateLifetime = oidcOptions.TokenValidation.ValidateLifetime,
                ValidateIssuerSigningKey = oidcOptions.TokenValidation.ValidateIssuerSigningKey,
                ClockSkew = oidcOptions.TokenValidation.ClockSkew,
                NameClaimType = oidcOptions.ClaimsMapping.NameClaimType,
                RoleClaimType = oidcOptions.ClaimsMapping.RoleClaimType,
                ValidAlgorithms = ResolveAllowedJwtAlgorithms(staticSigningKey),
            };

            // Set valid issuers based on configured providers
            var validIssuers = new HashSet<string>(StringComparer.Ordinal);

            if (oidcOptions.AzureAd?.IsValid == true)
            {
                var tenantId = oidcOptions.AzureAd.TenantId!;
                var azureIssuer = $"{oidcOptions.AzureAd.Instance}{tenantId}/v2.0";
                validIssuers.Add(azureIssuer);
                validIssuers.Add($"https://sts.windows.net/{tenantId}/");
            }

            if (oidcOptions.Google?.IsValid == true)
            {
                validIssuers.Add("https://accounts.google.com");
            }

            if (oidcOptions.Generic?.IsValid == true && !string.IsNullOrEmpty(oidcOptions.Generic.Authority))
            {
                validIssuers.Add(oidcOptions.Generic.Authority);
            }

            if (oidcOptions.Okta?.IsValid == true)
            {
                validIssuers.Add(oidcOptions.Okta.GetAuthority());
            }

            if (oidcOptions.Auth0?.IsValid == true)
            {
                validIssuers.Add(oidcOptions.Auth0.GetAuthority());
            }

            if (oidcOptions.TokenValidation.ValidIssuers.Length > 0)
            {
                foreach (var issuer in oidcOptions.TokenValidation.ValidIssuers)
                {
                    validIssuers.Add(issuer);
                }
            }

            options.TokenValidationParameters.ValidIssuers = validIssuers.ToArray();

            // Set valid audiences
            var validAudiences = new HashSet<string>(StringComparer.Ordinal);

            // Per-issuer audience map. Without this, ValidIssuers and ValidAudiences are
            // merged into flat sets and a token whose iss belongs to provider A but whose
            // aud is provider B's client id would validate (cross-issuer/audience pairing).
            // The AudienceValidator wired below uses this map to enforce that a token's
            // audience matches the audience(s) configured for its (already validated) issuer.
            var audiencesByIssuer = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            void MapIssuerAudiences(IEnumerable<string> issuers, IEnumerable<string> audiences)
            {
                foreach (var issuer in issuers)
                {
                    if (string.IsNullOrWhiteSpace(issuer))
                    {
                        continue;
                    }

                    if (!audiencesByIssuer.TryGetValue(issuer, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        audiencesByIssuer[issuer] = set;
                    }

                    foreach (var audience in audiences.Where(audience => !string.IsNullOrWhiteSpace(audience)))
                    {
                        set.Add(audience);
                    }
                }
            }

            if (oidcOptions.AzureAd?.IsValid == true)
            {
                var clientId = oidcOptions.AzureAd.ClientId!;
                var azureAudiences = new[] { clientId, $"api://{clientId}" };
                validAudiences.Add(clientId);
                validAudiences.Add($"api://{clientId}");

                var tenantId = oidcOptions.AzureAd.TenantId!;
                MapIssuerAudiences(
                    new[]
                    {
                        $"{oidcOptions.AzureAd.Instance}{tenantId}/v2.0",
                        $"https://sts.windows.net/{tenantId}/"
                    },
                    azureAudiences);
            }

            if (oidcOptions.Google?.IsValid == true)
            {
                validAudiences.Add(oidcOptions.Google.ClientId!);
                MapIssuerAudiences(GoogleIssuers, new[] { oidcOptions.Google.ClientId! });
            }

            if (oidcOptions.Generic?.IsValid == true)
            {
                validAudiences.Add(oidcOptions.Generic.ClientId!);
                if (!string.IsNullOrEmpty(oidcOptions.Generic.Authority))
                {
                    MapIssuerAudiences(new[] { oidcOptions.Generic.Authority! }, new[] { oidcOptions.Generic.ClientId! });
                }
            }

            if (oidcOptions.Okta?.IsValid == true)
            {
                validAudiences.Add(oidcOptions.Okta.ClientId!);
                MapIssuerAudiences(new[] { oidcOptions.Okta.GetAuthority() }, new[] { oidcOptions.Okta.ClientId! });
            }

            if (oidcOptions.Auth0?.IsValid == true)
            {
                var auth0Audiences = new List<string> { oidcOptions.Auth0.ClientId! };
                validAudiences.Add(oidcOptions.Auth0.ClientId!);
                if (!string.IsNullOrWhiteSpace(oidcOptions.Auth0.Audience))
                {
                    validAudiences.Add(oidcOptions.Auth0.Audience);
                    auth0Audiences.Add(oidcOptions.Auth0.Audience);
                }

                MapIssuerAudiences(new[] { oidcOptions.Auth0.GetAuthority() }, auth0Audiences);
            }

            if (oidcOptions.TokenValidation.ValidAudiences.Length > 0)
            {
                foreach (var audience in oidcOptions.TokenValidation.ValidAudiences)
                {
                    validAudiences.Add(audience);
                }
            }

            options.TokenValidationParameters.ValidAudiences = validAudiences.ToArray();

            // Enforce per-issuer -> audience pairing across multiple providers. The
            // validator only runs after issuer validation, so securityToken.Issuer is the
            // validated issuer. Issuers that have an explicit per-provider audience mapping
            // are restricted to those audiences; issuers without a mapping (e.g. supplied
            // only via TokenValidation.ValidIssuers, which carries no pairing metadata)
            // fall back to the merged ValidAudiences set so existing setups keep working.
            if (oidcOptions.TokenValidation.ValidateAudience && audiencesByIssuer.Count > 0)
            {
                var pairing = audiencesByIssuer;
                options.TokenValidationParameters.AudienceValidator = (audiences, securityToken, validationParameters) =>
                {
                    if (OidcTokenValidationParametersFactory.AcceptClientIdAudience(oidcOptions, securityToken))
                    {
                        return true;
                    }

                    var issuer = securityToken?.Issuer;
                    if (!string.IsNullOrWhiteSpace(issuer) && pairing.TryGetValue(issuer, out var allowedForIssuer))
                    {
                        return audiences is not null && audiences.Any(allowedForIssuer.Contains);
                    }

                    // Unknown/unpaired issuer: fall back to the merged audience set to
                    // preserve prior behavior for config-supplied ValidIssuers.
                    var fallback = validationParameters.ValidAudiences;
                    return audiences is not null && fallback is not null &&
                        audiences.Any(audience =>
                            fallback.Any(valid => string.Equals(valid, audience, StringComparison.Ordinal)));
                };
            }

            if (!string.IsNullOrWhiteSpace(staticSigningKey))
            {
                options.TokenValidationParameters.IssuerSigningKey =
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(staticSigningKey));
            }
            else if (discoveryAuthorities.Count == 1)
            {
                options.Authority = discoveryAuthorities[0].Authority;
            }

            // For multiple issuers, we need to disable automatic issuer validation
            // and handle it via ValidIssuers instead
            if (validIssuers.Count > 1)
            {
                options.TokenValidationParameters.ValidateIssuer = true;
            }

            options.RequireHttpsMetadata = oidcOptions.RequireHttps;

            // Event handlers for logging
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var bearer = ApiKeyAuthenticationFailure.InspectAuthorizationBearerHeaders(context.Request.Headers.Authorization);
                    if (!bearer.HasBearer)
                    {
                        return Task.CompletedTask;
                    }

                    if (bearer.HasMalformed || bearer.HasConflict || bearer.Token is null)
                    {
                        MarkBearerFailureIfApplicable(context.HttpContext);
                        context.Fail(bearer.HasConflict
                            ? "Conflicting Authorization Bearer header values were supplied."
                            : "Malformed Authorization Bearer header.");
                        return Task.CompletedTask;
                    }

                    context.Token = bearer.Token;
                    return Task.CompletedTask;
                },
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.JwtAuthenticationFailed(logger, context.Exception.Message);
                    MarkBearerFailureIfApplicable(context.HttpContext);
                    return Task.CompletedTask;
                },
                OnTokenValidated = async context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.JwtTokenValidated(logger);

                    // Mark this principal as governed by OAuth access-token scopes. The
                    // marker fires only for JwtBearer-validated access tokens — not interactive
                    // OIDC sign-in and not X-API-Key — so the operator scope authorizer knows to
                    // fail closed when a bearer token presents no recognized Honua MCP scope,
                    // while leaving every non-OAuth principal's grant decision untouched.
                    if (context.Principal?.Identity is ClaimsIdentity bearerIdentity)
                    {
                        // JsonWebTokenHandler may create a ClaimsIdentity whose
                        // AuthenticationType is a generic federation value rather than the
                        // concrete ticket scheme. Retain the scheme selected and validated by
                        // ASP.NET so shared tenant/audit/data boundaries can identify this as
                        // JwtBearer without consulting an issuer-supplied claim.
                        CanonicalSecurityActor.StampFrameworkClaim(
                            bearerIdentity,
                            CanonicalSecurityActor.AuthenticationSchemeClaim,
                            JwtBearerScheme);
                        CanonicalSecurityActor.StampFrameworkClaim(
                            bearerIdentity,
                            OperatorScopeCatalog.ScopeGovernedClaimType,
                            OperatorScopeCatalog.ScopeGovernedClaimValue);
                    }

                    // Scope governance proves only that the token is a validated OAuth access
                    // token; it does not prove that it represents a human session. Strip any
                    // issuer-supplied reserved marker, then derive it locally only from
                    // human-specific session evidence. A bare amr/auth_time claim is not enough:
                    // client-credentials tokens can carry either one.
                    if (context.Principal is { } validatedPrincipal)
                    {
                        InteractiveSessionPrincipal.ReplaceWithServerDerivedProvenance(
                            validatedPrincipal,
                            oidcOptions.ClaimsMapping.UserIdClaimType);
                    }

                    if (oidcOptions.TokenValidation.EnableTokenReplayProtection &&
                        context.HttpContext.Features.Get<LiveStreamRevalidationFeature>() is null &&
                        !context.HttpContext.IsAdminAuthSessionBridged())
                    {
                        var replays = context.HttpContext.RequestServices.GetService<ITokenReplayStore>();
                        var tokenKey = TryGetTokenReplayKey(context.SecurityToken);
                        if (!string.IsNullOrWhiteSpace(tokenKey))
                        {
                            var expiresOn = GetReplayCacheExpiration(context.SecurityToken, oidcOptions.TokenValidation, DateTime.UtcNow);
                            if (expiresOn is not { } expiration)
                            {
                                MarkBearerFailureIfApplicable(context.HttpContext);
                                context.Fail("Token exceeds the replay protection retention limit");
                                return;
                            }

                            var scope = ResolveTokenReplayScope(context.HttpContext, context.SecurityToken);
                            var scopedTokenKey = scope.KeyPrefix is null ? tokenKey : scope.KeyPrefix + tokenKey;
                            var registration = await TryRegisterTokenReplayAsync(
                                new TokenReplayPresentation(scopedTokenKey, expiration, scope),
                                replays,
                                oidcOptions.TokenValidation.ReplayProtectionFailClosed,
                                logger,
                                context.HttpContext.RequestAborted).ConfigureAwait(false);

                            if (registration.Result == TokenReplayRegistrationResult.ReplayDetected)
                            {
                                OidcAuthenticationLog.TokenReplayDetected(logger);
                                MarkBearerFailureIfApplicable(context.HttpContext);
                                context.Fail("Token replay detected");
                                return;
                            }

                            if (registration.Result == TokenReplayRegistrationResult.Unavailable)
                            {
                                OidcAuthenticationLog.TokenReplayProtectionUnavailableFailClosed(logger);
                                MarkBearerFailureIfApplicable(context.HttpContext);
                                context.Fail("Token replay protection unavailable");
                                return;
                            }

                            if (registration.Result == TokenReplayRegistrationResult.Continued)
                            {
                                OidcAuthenticationLog.TokenReplayContinuationAccepted(logger);
                            }

                            if (registration.Recorded)
                            {
                                context.HttpContext.Features.Set(new TokenReplayAdmissionFeature(tokenKey, scope));
                            }
                        }
                    }
                }
            };
        });

        ConfigureJwtBearerBackchannel(builder, discoveryAuthorities, oidcOptions);
    }

    private static void MarkBearerFailureIfApplicable(HttpContext context)
    {
        if (!ApiKeyAuthenticationFailure.IsEndpointOwnedBearerPath(context.Request.Path))
        {
            ApiKeyAuthenticationFailure.MarkBearerFailure(context);
        }
    }

    private static List<AuthorityDefinition> CollectDiscoveryAuthorities(OidcAuthenticationOptions oidcOptions)
    {
        var authorities = new List<AuthorityDefinition>();
        if (oidcOptions.AzureAd?.IsValid == true)
        {
            var tenantId = oidcOptions.AzureAd.TenantId!;
            authorities.Add(new AuthorityDefinition
            {
                Authority = $"{oidcOptions.AzureAd.Instance}{tenantId}/v2.0",
                IssuerAliases = [$"https://sts.windows.net/{tenantId}/"],
            });
        }

        if (oidcOptions.Generic?.IsValid == true && !string.IsNullOrWhiteSpace(oidcOptions.Generic.Authority))
        {
            authorities.Add(new AuthorityDefinition { Authority = oidcOptions.Generic.Authority });
        }

        if (oidcOptions.Okta?.IsValid == true)
        {
            authorities.Add(new AuthorityDefinition { Authority = oidcOptions.Okta.GetAuthority() });
        }

        if (oidcOptions.Auth0?.IsValid == true)
        {
            authorities.Add(new AuthorityDefinition { Authority = oidcOptions.Auth0.GetAuthority() });
        }

        if (oidcOptions.Google?.IsValid == true)
        {
            authorities.Add(new AuthorityDefinition { Authority = "https://accounts.google.com" });
        }

        return authorities;
    }

    private static void ConfigureJwtBearerBackchannel(
        AuthenticationBuilder builder,
        List<AuthorityDefinition> discoveryAuthorities,
        OidcAuthenticationOptions oidcOptions)
    {
        if (discoveryAuthorities.Count == 0)
        {
            return;
        }

        builder.Services.AddOptions<JwtBearerOptions>(JwtBearerScheme)
            .Configure<IServiceProvider>((options, serviceProvider) =>
            {
                var environment = serviceProvider.GetService<IHostEnvironment>();
                options.BackchannelHttpHandler ??= OidcBackchannelHttpHandler.CreateForOidc(new OidcBackchannelHandlerOptions
                {
                    Environment = environment,
                    GetOidcOptions = () => serviceProvider.GetService<IOptions<OidcAuthenticationOptions>>()?.Value ?? oidcOptions,
                    RuntimeProviders = serviceProvider.GetService<IOidcRuntimeProviderSource>(),
                });
                if (options.ConfigurationManager is not null)
                {
                    return;
                }

                var manager = CreateDiscoveryConfigurationManager(discoveryAuthorities, oidcOptions, serviceProvider);
                AttachJwksAutoRefresh(options, manager);
            });
    }

    private static MultiAuthorityConfigurationManager CreateDiscoveryConfigurationManager(
        IReadOnlyCollection<AuthorityDefinition> discoveryAuthorities,
        OidcAuthenticationOptions oidcOptions,
        IServiceProvider serviceProvider)
    {
        var environment = serviceProvider.GetService<IHostEnvironment>();
        var policy = oidcOptions.RequireHttps
            ? DiscoveryEndpointPolicy.Strict
            : DiscoveryEndpointPolicy.AllowHttp;
        if (OidcBackchannelHttpHandler.AllowsPrivateNetworks(environment) || oidcOptions.AllowPrivateNetworkAuthorities)
        {
            policy |= DiscoveryEndpointPolicy.AllowPrivateNetworks;
        }

        var refreshOptions = new JwksRefreshOptions
        {
            UnknownKidRefreshCooldown = oidcOptions.TokenValidation.UnknownKidRefreshCooldown,
            TimeProvider = serviceProvider.GetService<TimeProvider>(),
            Logger = serviceProvider.GetService<ILogger<MultiAuthorityConfigurationManager>>(),
            BackchannelHttpClient = !OidcBackchannelHttpHandler.AllowsPrivateNetworks(environment)
                && oidcOptions.AllowPrivateNetworkAuthorities
                ? OidcBackchannelHttpHandler.CreateClientForOidc(new OidcBackchannelHandlerOptions
                {
                    Environment = environment,
                    GetOidcOptions = () => serviceProvider.GetService<IOptions<OidcAuthenticationOptions>>()?.Value ?? oidcOptions,
                    RuntimeProviders = serviceProvider.GetService<IOidcRuntimeProviderSource>(),
                })
                : null,
        };
        return new MultiAuthorityConfigurationManager(discoveryAuthorities, policy, refreshOptions);
    }

    private static void AttachJwksAutoRefresh(
        JwtBearerOptions options,
        MultiAuthorityConfigurationManager manager)
    {
        options.ConfigurationManager = manager;
        options.RefreshOnIssuerKeyNotFound = false;
        manager.BindIssuerSigningKeys(options.TokenValidationParameters);
        options.TokenHandlers.Clear();
        options.TokenHandlers.Add(new JwksAutoRefreshTokenHandler(manager));
    }

    private static void ConfigureOpenIdConnectBackchannel(AuthenticationBuilder builder, string scheme)
    {
        builder.Services.AddOptions<OpenIdConnectOptions>(scheme)
            .Configure<IServiceProvider>(static (options, serviceProvider) =>
                options.BackchannelHttpHandler ??= OidcBackchannelHttpHandler.CreateForOidc(new OidcBackchannelHandlerOptions
                {
                    Environment = serviceProvider.GetService<IHostEnvironment>(),
                    GetOidcOptions = () => serviceProvider.GetService<IOptions<OidcAuthenticationOptions>>()?.Value,
                    RuntimeProviders = serviceProvider.GetService<IOidcRuntimeProviderSource>(),
                }));
    }

    // Every node records a presented token in the shared replay store, so a token used on one node is a replay on another.
    internal static async Task<TokenReplayRegistration> TryRegisterTokenReplayAsync(
        TokenReplayPresentation presentation,
        ITokenReplayStore? replays,
        bool failClosed,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var lifetime = presentation.ExpiresOn - DateTime.UtcNow;
        if (lifetime <= TimeSpan.Zero)
        {
            return new(TokenReplayRegistrationResult.Unavailable, Recorded: false);
        }

        if (replays is null)
        {
            OidcAuthenticationLog.TokenReplayCacheUnavailable(logger);
            return failClosed ? UnrecordedRefusal : UnrecordedAdmission;
        }

        try
        {
            var registration = await replays.TryRegisterAsync(
                new TokenReplayRegistrationRequest(presentation.TokenKey, presentation.Scope.RegistrationValue, lifetime),
                cancellationToken).ConfigureAwait(false);
            return registration.Registered
                ? new(TokenReplayRegistrationResult.Registered, Recorded: true)
                : new(ClassifyReusedToken(registration.ExistingMarker, presentation.Scope), Recorded: true);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            OidcAuthenticationLog.TokenReplayStoreAccessFailed(logger, storeFailure);
            return failClosed ? UnrecordedRefusal : UnrecordedAdmission;
        }
    }

    private static readonly TokenReplayRegistration UnrecordedRefusal = new(TokenReplayRegistrationResult.Unavailable, Recorded: false);

    private static readonly TokenReplayRegistration UnrecordedAdmission = new(TokenReplayRegistrationResult.Skipped, Recorded: false);

    private static void ResolveOidcSecrets(OidcAuthenticationOptions options)
    {
        // Each provider's secret is resolved through a single non-null-narrowed local so
        // there is exactly one null check per provider (the original
        // `options.X?.ClientSecret = ResolveSecretReference(options.X?.ClientSecret, ...)`
        // form redundantly re-tested the already-proven-non-null receiver inside the RHS).
        if (options.AzureAd is { } azureAd)
        {
            azureAd.ClientSecret = ResolveSecretReference(azureAd.ClientSecret, "Oidc:AzureAd:ClientSecret");
        }

        if (options.Google is { } google)
        {
            google.ClientSecret = ResolveSecretReference(google.ClientSecret, "Oidc:Google:ClientSecret");
        }

        if (options.Generic is { } generic)
        {
            generic.ClientSecret = ResolveSecretReference(generic.ClientSecret, "Oidc:Generic:ClientSecret");
        }

        if (options.Okta is { } okta)
        {
            okta.ClientSecret = ResolveSecretReference(okta.ClientSecret, "Oidc:Okta:ClientSecret");
        }

        if (options.Auth0 is { } auth0)
        {
            auth0.ClientSecret = ResolveSecretReference(auth0.ClientSecret, "Oidc:Auth0:ClientSecret");
        }
    }

    private static string? ResolveSecretReference(string? value, string settingName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        if (!value.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var envVar = value[4..].Trim();
        if (string.IsNullOrWhiteSpace(envVar))
        {
            throw new InvalidOperationException($"Invalid secret reference for {settingName}. Expected env:VARIABLE_NAME.");
        }

        var resolved = Environment.GetEnvironmentVariable(envVar);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            throw new InvalidOperationException($"Environment variable '{envVar}' is not set for {settingName}.");
        }

        return resolved;
    }

    private static string? TryGetTokenReplayKey(SecurityToken token)
    {
        if (token is not (JwtSecurityToken or JsonWebToken))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(token.Id))
        {
            return $"jti:{NormalizeReplayIssuer(token.Issuer)}:{token.Id}";
        }

        return EncodedTokenFingerprint(token) is { } fingerprint ? $"raw:{fingerprint}" : null;
    }

    private static string? EncodedTokenFingerprint(SecurityToken token)
    {
        var encoded = token switch
        {
            JwtSecurityToken jwt => jwt.RawData,
            JsonWebToken jwt => jwt.EncodedToken,
            _ => null
        };
        return string.IsNullOrWhiteSpace(encoded) ? null
            : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(encoded)));
    }

    private static string NormalizeReplayIssuer(string? issuer)
    {
        if (string.IsNullOrWhiteSpace(issuer))
        {
            return "unknown";
        }

        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(issuer));
        return Convert.ToHexStringLower(hash);
    }

    internal static DateTime? GetReplayCacheExpiration(SecurityToken token, TokenValidationOptions options, DateTime now)
    {
        if (token.ValidTo == DateTime.MinValue)
        {
            return null;
        }

        var remainingLifetime = token.ValidTo.ToUniversalTime() - now;
        var maximumRetention = options.TokenReplayCacheDuration > TimeSpan.Zero
            ? options.TokenReplayCacheDuration : TimeSpan.FromHours(24);
        if (remainingLifetime <= -options.ClockSkew || remainingLifetime > maximumRetention - options.ClockSkew)
        {
            return null;
        }

        return token.ValidTo.ToUniversalTime().Add(options.ClockSkew);
    }

    internal enum TokenReplayRegistrationResult
    {
        Registered,
        ReplayDetected,
        Skipped,

        Continued,

        Reused,

        Unavailable
    }

    private static void ConfigureAzureAdAuthentication(
        AuthenticationBuilder builder,
        AzureAdProviderOptions azureAdOptions,
        OidcAuthenticationOptions oidcOptions)
    {
        builder.AddOpenIdConnect(AzureAdScheme, "Azure AD", options =>
        {
            options.Authority = $"{azureAdOptions.Instance}{azureAdOptions.TenantId}/v2.0";
            options.ClientId = azureAdOptions.ClientId;
            options.ClientSecret = azureAdOptions.ClientSecret;
            options.CallbackPath = azureAdOptions.CallbackPath;
            options.SignedOutCallbackPath = azureAdOptions.SignedOutCallbackPath;
            options.ResponseType = "code";
            options.UsePkce = true;
            options.SaveTokens = true;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.RequireHttpsMetadata = oidcOptions.RequireHttps;

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = oidcOptions.ClaimsMapping.NameClaimType,
                RoleClaimType = oidcOptions.ClaimsMapping.RoleClaimType,
            };

            foreach (var scope in azureAdOptions.Scopes)
            {
                options.Scope.Add(scope);
            }

            options.Events = new OpenIdConnectEvents
            {
                OnRemoteSignOut = OidcHandlerCallbacks.CompleteRemoteSignOutAsync,
                OnRemoteFailure = OidcHandlerCallbacks.RefuseRemoteFailureAsync,
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcAuthenticationFailed(logger, AzureAdScheme, context.Exception.Message);
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcTokenValidated(logger, AzureAdScheme);
                    return Task.CompletedTask;
                }
            };
        });
    }

    private static void ConfigureGoogleAuthentication(
        AuthenticationBuilder builder,
        GoogleProviderOptions googleOptions,
        OidcAuthenticationOptions oidcOptions)
    {
        builder.AddOpenIdConnect(GoogleScheme, "Google", options =>
        {
            options.Authority = "https://accounts.google.com";
            options.ClientId = googleOptions.ClientId;
            options.ClientSecret = googleOptions.ClientSecret;
            options.CallbackPath = googleOptions.CallbackPath;
            options.ResponseType = "code";
            options.UsePkce = true;
            options.SaveTokens = true;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.RequireHttpsMetadata = oidcOptions.RequireHttps;

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = oidcOptions.ClaimsMapping.NameClaimType,
                RoleClaimType = oidcOptions.ClaimsMapping.RoleClaimType,
            };

            foreach (var scope in googleOptions.Scopes)
            {
                options.Scope.Add(scope);
            }

            options.Events = new OpenIdConnectEvents
            {
                OnRemoteSignOut = OidcHandlerCallbacks.CompleteRemoteSignOutAsync,
                OnRemoteFailure = OidcHandlerCallbacks.RefuseRemoteFailureAsync,
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcAuthenticationFailed(logger, GoogleScheme, context.Exception.Message);
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcTokenValidated(logger, GoogleScheme);
                    return Task.CompletedTask;
                }
            };
        });
    }

    private static void ConfigureGenericOidcAuthentication(
        AuthenticationBuilder builder,
        GenericOidcProviderOptions genericOptions,
        OidcAuthenticationOptions oidcOptions)
    {
        builder.AddOpenIdConnect(OidcScheme, genericOptions.DisplayName, options =>
        {
            options.Authority = genericOptions.Authority;
            options.ClientId = genericOptions.ClientId;
            options.ClientSecret = genericOptions.ClientSecret;
            options.CallbackPath = genericOptions.CallbackPath;
            options.SignedOutCallbackPath = genericOptions.SignedOutCallbackPath;
            // Generic OIDC is intentionally constrained to authorization code + PKCE.
            options.ResponseType = "code";
            options.UsePkce = true;
            options.SaveTokens = genericOptions.SaveTokens;
            options.GetClaimsFromUserInfoEndpoint = genericOptions.GetClaimsFromUserInfoEndpoint;
            options.RequireHttpsMetadata = oidcOptions.RequireHttps;

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = oidcOptions.ClaimsMapping.NameClaimType,
                RoleClaimType = oidcOptions.ClaimsMapping.RoleClaimType,
            };

            foreach (var scope in genericOptions.Scopes)
            {
                options.Scope.Add(scope);
            }

            options.Events = new OpenIdConnectEvents
            {
                OnRemoteSignOut = OidcHandlerCallbacks.CompleteRemoteSignOutAsync,
                OnRemoteFailure = OidcHandlerCallbacks.RefuseRemoteFailureAsync,
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcAuthenticationFailed(logger, OidcScheme, context.Exception.Message);
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcTokenValidated(logger, OidcScheme);
                    return Task.CompletedTask;
                }
            };
        });
    }

    private static void ConfigureOktaAuthentication(
        AuthenticationBuilder builder,
        OktaProviderOptions oktaOptions,
        OidcAuthenticationOptions oidcOptions)
    {
        builder.AddOpenIdConnect(OktaScheme, "Okta", options =>
        {
            options.Authority = oktaOptions.GetAuthority();
            options.ClientId = oktaOptions.ClientId;
            options.ClientSecret = oktaOptions.ClientSecret;
            options.CallbackPath = oktaOptions.CallbackPath;
            options.SignedOutCallbackPath = oktaOptions.SignedOutCallbackPath;
            options.ResponseType = "code";
            options.UsePkce = true;
            options.SaveTokens = true;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.RequireHttpsMetadata = oidcOptions.RequireHttps;

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = oidcOptions.ClaimsMapping.NameClaimType,
                RoleClaimType = oidcOptions.ClaimsMapping.RoleClaimType,
            };

            foreach (var scope in oktaOptions.Scopes)
            {
                options.Scope.Add(scope);
            }

            if (oktaOptions.RequestGroupsClaim)
            {
                options.Scope.Add("groups");
            }

            options.Events = new OpenIdConnectEvents
            {
                OnRemoteSignOut = OidcHandlerCallbacks.CompleteRemoteSignOutAsync,
                OnRemoteFailure = OidcHandlerCallbacks.RefuseRemoteFailureAsync,
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcAuthenticationFailed(logger, OktaScheme, context.Exception.Message);
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcTokenValidated(logger, OktaScheme);
                    return Task.CompletedTask;
                }
            };
        });
    }

    private static void ConfigureAuth0Authentication(
        AuthenticationBuilder builder,
        Auth0ProviderOptions auth0Options,
        OidcAuthenticationOptions oidcOptions)
    {
        builder.AddOpenIdConnect(Auth0Scheme, "Auth0", options =>
        {
            options.Authority = auth0Options.GetAuthority();
            options.ClientId = auth0Options.ClientId;
            options.ClientSecret = auth0Options.ClientSecret;
            options.CallbackPath = auth0Options.CallbackPath;
            options.SignedOutCallbackPath = auth0Options.SignedOutCallbackPath;
            options.ResponseType = "code";
            options.UsePkce = true;
            options.SaveTokens = true;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.RequireHttpsMetadata = oidcOptions.RequireHttps;

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = oidcOptions.ClaimsMapping.NameClaimType,
                RoleClaimType = oidcOptions.ClaimsMapping.RoleClaimType,
            };

            foreach (var scope in auth0Options.Scopes)
            {
                options.Scope.Add(scope);
            }

            var audience = auth0Options.Audience;

            options.Events = new OpenIdConnectEvents
            {
                OnRemoteSignOut = OidcHandlerCallbacks.CompleteRemoteSignOutAsync,
                OnRemoteFailure = OidcHandlerCallbacks.RefuseRemoteFailureAsync,
                OnRedirectToIdentityProvider = context =>
                {
                    // Auth0 requires the audience parameter to issue access tokens
                    if (!string.IsNullOrWhiteSpace(audience))
                    {
                        context.ProtocolMessage.SetParameter("audience", audience);
                    }

                    return Task.CompletedTask;
                },
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcAuthenticationFailed(logger, Auth0Scheme, context.Exception.Message);
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcAuthenticationOptions>>();
                    OidcAuthenticationLog.OidcTokenValidated(logger, Auth0Scheme);
                    return Task.CompletedTask;
                }
            };
        });
    }

    private static void PopulateAdditionalRoleClaimTypes(OidcAuthenticationOptions options)
    {
        var additionalTypes = new List<string>(options.ClaimsMapping.AdditionalRoleClaimTypes);

        // Okta: add "groups" when RequestGroupsClaim is true
        if (options.Okta?.IsValid == true && options.Okta.RequestGroupsClaim &&
            !additionalTypes.Contains("groups", StringComparer.OrdinalIgnoreCase))
        {
            additionalTypes.Add("groups");
        }

        // Auth0: add namespace-prefixed roles and permissions when RoleClaimNamespace is set
        if (options.Auth0?.IsValid == true && !string.IsNullOrWhiteSpace(options.Auth0.RoleClaimNamespace))
        {
            var ns = options.Auth0.RoleClaimNamespace.TrimEnd('/');
            var rolesClaim = $"{ns}/roles";
            var permissionsClaim = $"{ns}/permissions";

            if (!additionalTypes.Contains(rolesClaim, StringComparer.OrdinalIgnoreCase))
            {
                additionalTypes.Add(rolesClaim);
            }

            if (!additionalTypes.Contains(permissionsClaim, StringComparer.OrdinalIgnoreCase))
            {
                additionalTypes.Add(permissionsClaim);
            }
        }

        options.ClaimsMapping.AdditionalRoleClaimTypes = additionalTypes.ToArray();
    }
}

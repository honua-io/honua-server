// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Honua.Infrastructure.Models;

namespace Honua.Infrastructure.Authentication;

public static class PortalTokenAuthenticationExtensions
{
    internal static readonly object AuthenticationFailureKey = new();

    internal static readonly object QueryCredentialKey = new();
    public const string PortalTokenScheme = PortalTokenIssuer.AuthSchemeName;

    public static IServiceCollection AddPortalTokenAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<PortalTokenAuthenticationOptions>()
            .Bind(configuration.GetSection(PortalTokenAuthenticationOptions.SectionName))
            .ValidateOnStart();

        services
            .AddOptions<PortalCredentialVerifierOptions>()
            .Bind(configuration.GetSection(PortalCredentialVerifierOptions.SectionName))
            .ValidateOnStart();

        services.TryAddSingletonPortalTokenIssuer();
        services.TryAddSingletonScopedJobTokenIssuer();
        services.TryAddPortalCredentialVerifier();
        services.TryAddPortalAccessProjection(configuration);
        services.TryAddPortalOAuthBridge();

        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, PortalTokenAuthenticationHandler>(
                PortalTokenScheme,
                static _ => { });

        return services;
    }

    // This middleware runs after authentication and before tenant resolution so downstream handlers see the hydrated principal.
    public static IApplicationBuilder UsePortalTokenAuthentication(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<PortalTokenAuthenticationMiddleware>();
    }

    internal static bool HasAuthenticationFailure(HttpContext context)
        => context.Items.TryGetValue(AuthenticationFailureKey, out var failure) && failure is true;

    // An invalid portal token is rejected after the invalid-credential throttle has metered the request, so repeated bad credentials still consume the source-IP bucket, and the response stays the GeoServices 498.
    public static IApplicationBuilder UsePortalTokenAuthenticationRejection(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (!HasAuthenticationFailure(context))
            {
                await next().ConfigureAwait(false);
                return;
            }

            AuthenticationChallenge.AppendUniqueChallenge(context, "Bearer");
            await StandardErrorHelpers.CreateInvalidToken(context).ExecuteAsync(context).ConfigureAwait(false);
        });
    }

    private static void TryAddSingletonPortalTokenIssuer(this IServiceCollection services)
    {
        // Re-checks the credential a stored token was minted from on every restore.
        // Registered unconditionally, including when an operator supplies a custom issuer, so
        // the binding is never silently absent.
        services.TryAddSingleton<IPortalTokenSourceValidator>(sp => new PortalTokenSourceValidator(
            sp,
            sp.GetService<TimeProvider>()));

        if (!services.Any(d => d.ServiceType == typeof(IPortalTokenIssuer)))
        {
            services.TryAddSingleton<Honua.Infrastructure.Security.ISecurityTokenStore, Honua.Infrastructure.Security.InMemorySecurityTokenStore>();
            services.AddSingleton<IPortalTokenIssuer>(sp => new PortalTokenIssuer(
                sp.GetRequiredService<Honua.Infrastructure.Security.ISecurityTokenStore>(),
                sp.GetRequiredService<ILogger<PortalTokenIssuer>>(),
                sp));
        }
    }

    // The scoped-job issuer is a separate singleton so a portal token is never asked to carry a job-bound attenuation.
    private static void TryAddSingletonScopedJobTokenIssuer(this IServiceCollection services)
    {
        if (!services.Any(d => d.ServiceType == typeof(IScopedJobTokenIssuer)))
        {
            services.TryAddSingleton<Honua.Infrastructure.Security.ISecurityTokenStore, Honua.Infrastructure.Security.InMemorySecurityTokenStore>();
            services.AddSingleton<IScopedJobTokenIssuer, ScopedJobTokenIssuer>();
        }
    }

    private static void TryAddPortalCredentialVerifier(this IServiceCollection services)
    {
        // The OAuth bridge constructs OidcPortalCredentialVerifier directly. Register
        // that concrete type and its cache even when an operator already supplied
        // IPortalCredentialVerifier; skipping them makes /sharing/rest/oauth2/authorize
        // fail during activation. The custom verifier still wins the interface.
        services.TryAddSingleton(static provider => OidcConfigurationManagerCache.CreateForOidc(
            CreateOidcBackchannelOptions(provider)));
        services.TryAddScoped<AdminPortalCredentialVerifier>();
        services.TryAddScoped<OidcPortalCredentialVerifier>();

        if (services.Any(d => d.ServiceType == typeof(IPortalCredentialVerifier)))
        {
            return;
        }

        // The admin verifier (admin password / admin API key) remains the default
        // and community option. The OIDC-backed verifier is opt-in and, when
        // enabled, may fall back to the admin verifier so admin/API-key access
        // keeps working alongside named-user login.
        services.AddScoped<IPortalCredentialVerifier>(static provider =>
        {
            var options = provider.GetRequiredService<IOptions<PortalCredentialVerifierOptions>>().Value;
            var admin = CountAttempts(provider, provider.GetRequiredService<AdminPortalCredentialVerifier>());

            if (!options.UseOidc)
            {
                return admin;
            }

            var oidc = provider.GetRequiredService<OidcPortalCredentialVerifier>();
            return options.FallBackToAdminVerifier
                ? new CompositePortalCredentialVerifier(oidc, admin)
                : oidc;
        });
    }

    private static IPortalCredentialVerifier CountAttempts(IServiceProvider provider, AdminPortalCredentialVerifier admin)
        => provider.GetService<AuthenticationAttemptGate>() is { } gate
            ? new AttemptCountingPortalCredentialVerifier(admin, gate, provider.GetRequiredService<IHttpContextAccessor>())
            : admin;

    private static void TryAddPortalOAuthBridge(this IServiceCollection services)
    {
        // The GSR OAuth2 named-user bridge composes the existing OIDC
        // identity core and IPortalTokenIssuer rather than introducing a parallel
        // auth subsystem (ADR-0049). The store/broker/token-service are scoped to
        // the request like the credential verifier; the store is registered as a
        // singleton because it is stateless over the shared security token store.
        services.TryAddSingleton<OidcRuntimeProviderRegistry>();
        services.TryAddSingleton<IOidcRuntimeProviderSource>(static provider =>
            provider.GetRequiredService<OidcRuntimeProviderRegistry>());
        services.TryAddSingleton<Honua.Infrastructure.Security.ISecurityTokenStore, Honua.Infrastructure.Security.InMemorySecurityTokenStore>();
        services.TryAddSingleton<PortalOAuthStore>();

        // First-class OAuth2 client registry + scope catalogue (ADR-0053 Increment
        // 2). Singletons mirror the in-memory IAdminApiKeyStore pattern: no parallel
        // durable token store (ADR-0049). They are additive — the flag-gated
        // Increment-1 client_credentials path keeps working via the API-key fallback.
        services.TryAddSingleton<IOAuthClientStore>(sp => new InMemoryOAuthClientStore(sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new PortalOAuthClientBinding(
            sp.GetRequiredService<IOAuthClientStore>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.TryAddSingleton<IOAuthScopeCatalogue, InMemoryOAuthScopeCatalogue>();

        // Process-local defaults for non-Postgres providers. The server's Postgres
        // composition registers durable stores first, so TryAdd preserves them.
        // Both profiles compose the shared identity/role model.
        services.TryAddSingleton<IPortalGroupStore>(
            sp => new InMemoryPortalGroupStore(sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IPortalItemSharingStore, InMemoryPortalItemSharingStore>();
        services.AddHttpContextAccessor();
        services.TryAddSingleton<Honua.Core.Features.Security.Abstractions.IPortalResourceReadAuthorizer, PortalResourceReadAuthorizer>();

        // Optional JWT access-token format + RFC 7662 introspection (ADR-0068)
        // and pluggable IdP/OIDC federation for client_credentials (ADR-0053
        // Increment 3). All strictly opt-in via options; registering the
        // services unconditionally keeps the flag-off path a no-op (the services
        // report disabled and the token service falls back to the opaque/in-tree
        // paths) so there is no behaviour change by default.
        services.TryAddSingleton<PortalJwtAccessTokenService>();
        services.TryAddSingleton<ClientCredentialsFederationService>();
        services.AddScoped<PortalTokenIntrospectionService>();
        services.AddScoped<PortalOAuthRevocationService>();

        services.TryAddScoped(CreatePortalOAuthBrokerDependencies);
        services.AddScoped<PortalOAuthBroker>();
        services.TryAddScoped<IPortalOAuthIdpRefresher>(static sp => sp.GetRequiredService<PortalOAuthBroker>());
        services.AddScoped(CreatePortalOAuthTokenService);

        if (!services.Any(d => d.ServiceType == typeof(IHttpClientFactory)))
        {
            services.AddHttpClient();
        }

        services.AddHttpClient(PortalOAuthBroker.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static provider =>
                OidcBackchannelHttpHandler.CreateForOidc(CreateOidcBackchannelOptions(provider)));
        services.AddHttpClient(ClientCredentialsFederationService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static provider =>
                OidcBackchannelHttpHandler.CreateForEnvironment(provider.GetService<IHostEnvironment>()));
    }

    private static OidcBackchannelHandlerOptions CreateOidcBackchannelOptions(IServiceProvider provider) => new()
    {
        Environment = provider.GetService<IHostEnvironment>(),
        GetOidcOptions = () => provider.GetService<IOptions<OidcAuthenticationOptions>>()?.Value,
        RuntimeProviders = provider.GetService<IOidcRuntimeProviderSource>(),
    };

    private static PortalOAuthTokenService CreatePortalOAuthTokenService(IServiceProvider services) => new(
        services.GetRequiredService<IPortalTokenIssuer>(),
        services.GetRequiredService<PortalOAuthStore>(),
        services.GetRequiredService<IAdminApiKeyStore>(),
        services.GetRequiredService<IOAuthClientStore>(),
        services.GetRequiredService<IOAuthScopeCatalogue>(),
        services.GetRequiredService<PortalJwtAccessTokenService>(),
        services.GetRequiredService<ClientCredentialsFederationService>(),
        services.GetRequiredService<IOptions<PortalTokenAuthenticationOptions>>(),
        services.GetService<IPrincipalMembershipSource>())
    {
        IdpRefresher = services.GetService<IPortalOAuthIdpRefresher>(),
        TimeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System,
    };

    private static PortalOAuthBrokerDependencies CreatePortalOAuthBrokerDependencies(IServiceProvider services) => new()
    {
        OidcOptions = services.GetRequiredService<IOptions<OidcAuthenticationOptions>>(),
        OidcCredentialVerifier = services.GetRequiredService<OidcPortalCredentialVerifier>(),
        Store = services.GetRequiredService<PortalOAuthStore>(),
        HttpClientFactory = services.GetRequiredService<IHttpClientFactory>(),
        Logger = services.GetRequiredService<ILogger<PortalOAuthBroker>>(),
        RuntimeProviders = services.GetService<IOidcRuntimeProviderSource>(),
        HostEnvironment = services.GetService<IHostEnvironment>(),
    };

    private static void TryAddPortalAccessProjection(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<PortalAccessProjection>(_ =>
        {
            // The Portal access/visibility projection is off-by-default so the
            // facade never exposes a discovery surface unless an operator opts in,
            // consistent with the entitlement-gated generateToken surface.
            var enabled = configuration.GetValue(
                $"{PortalAccessProjectionConfiguration.SectionName}:Enabled",
                defaultValue: false);
            return new PortalAccessProjection(enabled);
        });
    }
}

public static class PortalAccessProjectionConfiguration
{
    public const string SectionName = "Authentication:PortalAccessProjection";
}

internal sealed class PortalTokenAuthenticationMiddleware(
    RequestDelegate next,
    IOptionsMonitor<PortalTokenAuthenticationOptions> options)
{
    private const string GeoServicesAuthorizationHeader = "X-Esri-Authorization";

    private readonly RequestDelegate _next = next;
    private readonly IOptionsMonitor<PortalTokenAuthenticationOptions> _options = options;

    public async Task InvokeAsync(HttpContext context)
    {
        // A GeoServices credential header is judged even beside another credential, so a refused value is never masked;
        // it never replaces an identity another credential already established.
        var authenticated = IsAuthenticated(context);
        if (!ScopedJobAuthentication.HasCandidate(context) && _options.CurrentValue.Enabled &&
            (!authenticated || HasGeoServicesAuthorizationHeader(context)) &&
            CarriesPortalTokenIndicator(context))
        {
            var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme).ConfigureAwait(false);
            if (result.Succeeded && result.Principal is not null && !authenticated)
            {
                context.User = result.Principal;
                context.Features.Set(new LiveStreamAdmissionFeature(PortalTokenAuthenticationExtensions.PortalTokenScheme, result.Properties?.ExpiresUtc));
                if (context.Items.ContainsKey(PortalTokenAuthenticationExtensions.QueryCredentialKey))
                {
                    // RFC 6750 §2.3: a response to a request whose credential was in the URI
                    // must be Cache-Control: private. OnStarting runs after the endpoint (and
                    // any endpoint-registered callback) has set its own policy, so the merge
                    // sees the final value on every route, tiles and OGC included.
                    context.Response.OnStarting(static state =>
                    {
                        Honua.Infrastructure.Caching.UriCredentialResponseCachePolicy.Apply(((HttpContext)state).Response);
                        return Task.CompletedTask;
                    }, context);
                }
            }
            else if (!result.Succeeded && result.Failure is not null && IsGeoServicesPortalRequest(context))
            {
                context.Items[PortalTokenAuthenticationExtensions.AuthenticationFailureKey] = true;
                ApiKeyAuthenticationFailure.Clear(context);
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    private static bool IsAuthenticated(HttpContext context)
        => context.User?.Identity?.IsAuthenticated == true;

    private static bool HasGeoServicesAuthorizationHeader(HttpContext context)
        => context.Request.Headers.TryGetValue(GeoServicesAuthorizationHeader, out var values) && HasBearerPrefix(values);

    private static bool CarriesPortalTokenIndicator(HttpContext context)
    {
        if (context.Request.Query.ContainsKey(PortalTokenAuthenticationHandler.TokenQueryParameter))
        {
            return true;
        }

        if (context.Request.Headers.TryGetValue(GeoServicesAuthorizationHeader, out var esri) &&
            HasBearerPrefix(esri))
        {
            return true;
        }

        if (context.Request.Headers.TryGetValue("Authorization", out var auth) && HasBearerPrefix(auth))
        {
            // Defer to PortalToken only when no JWT-Bearer scheme is configured —
            // here we accept the cooperative attempt because a portal-token value
            // is opaque hex and never validates as a JWT, so dual schemes can
            // safely coexist.
            return true;
        }

        // Only standard URL-encoded forms carry the GSR POST token transport.
        // OAuth endpoints use form fields such as RFC 7009's `token` as operation
        // operands, not request credentials, so they must retain anonymous semantics.
        // Multipart and arbitrary request bodies must never trigger credential parsing.
        if (!context.Request.Path.StartsWithSegments("/sharing/rest/oauth2", StringComparison.OrdinalIgnoreCase) &&
            PortalTokenAuthenticationHandler.HasFormUrlEncodedContentType(context.Request))
        {
            return true;
        }

        return false;
    }

    private static bool IsGeoServicesPortalRequest(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/rest"))
        {
            return true;
        }

        // OAuth2 uses `token` as an operation operand on revoke/introspect, so an
        // unknown operand must not be mistaken for an invalid request credential.
        return context.Request.Path.StartsWithSegments("/sharing/rest") &&
            !context.Request.Path.StartsWithSegments("/sharing/rest/oauth2");
    }

    private static bool HasBearerPrefix(Microsoft.Extensions.Primitives.StringValues values)
    {
        return values.Any(value =>
            !string.IsNullOrWhiteSpace(value) &&
            value.StartsWith(PortalTokenAuthenticationHandler.BearerPrefix, StringComparison.OrdinalIgnoreCase));
    }
}

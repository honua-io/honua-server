// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Identity.Saml;
using Honua.Server.Features.Identity.Scim;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Identity;

public static class IdentityServiceCollectionExtensions
{
    public static IServiceCollection AddEnterpriseIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<ScimProvisioningOptions>()
            .Bind(configuration.GetSection(ScimProvisioningOptions.SectionName))
            .Validate(
                static options => !SecretResolver.IsAnySecretReference(options.BearerToken),
                "Scim:BearerToken must be resolved before startup and cannot contain a secret reference.")
            .Validate(
                static options => string.IsNullOrEmpty(options.BearerToken)
                    || (!string.IsNullOrWhiteSpace(options.BearerToken)
                        && options.BearerToken.Length >= ScimProvisioningOptions.MinimumBearerTokenLength),
                "Scim:BearerToken must contain at least 32 characters when provisioning is enabled.")
            .Validate<IOptions<SamlAuthenticationOptions>, IOptions<OidcAuthenticationOptions>>(
                static (options, saml, oidc) => string.IsNullOrWhiteSpace(options.BearerToken)
                    || IsSignInIssuer(options.OidcIssuer, saml.Value, oidc.Value),
                "Scim:OidcIssuer must be an absolute HTTP(S) URI of at most 2048 characters "
                    + "when Scim:BearerToken enables provisioning, or 'saml:' followed by Saml:IdpEntityId "
                    + "when users sign in through SAML.")
            .ValidateOnStart();

        services.AddOptions<SamlAuthenticationOptions>()
            .Bind(configuration.GetSection(SamlAuthenticationOptions.SectionName))
            .ValidateOnStart();
        services.TryAddSingleton<IValidateOptions<SamlAuthenticationOptions>, SamlAuthenticationOptionsValidator>();
        services.TryAddSingleton<Honua.Infrastructure.Security.ITokenReplayStore, Honua.Infrastructure.Security.InMemoryTokenReplayStore>();
        services.TryAddSingleton<SamlAssertionReplayCache>();
        services.TryAddSingleton<SamlAssertionValidator>();
        services.TryAddSingleton<SamlLogoutRequestValidator>();
        services.TryAddSingleton<SamlRequestCorrelation>();
        services.TryAddSingleton<SamlSessionIndex>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Honua.Infrastructure.Security.IExternalIdentityProviderSource, SamlIdentityProviderSource>());

        return services;
    }

    // Deactivating a provisioned user ends only sessions with the same issuer, so a SAML-only install must name the SAML issuer.
    private static bool IsSignInIssuer(string? issuer, SamlAuthenticationOptions saml, OidcAuthenticationOptions oidc)
        => saml.Enabled && string.Equals(issuer?.Trim(), saml.SessionIssuer, StringComparison.Ordinal)
            || (IsValidOidcIssuer(issuer) && (!saml.Enabled || oidc.Enabled));

    private static bool IsValidOidcIssuer(string? issuer)
        => !string.IsNullOrWhiteSpace(issuer)
           && issuer.Length <= 2048
           && Uri.TryCreate(issuer, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
           && string.IsNullOrEmpty(uri.Query)
           && string.IsNullOrEmpty(uri.Fragment);
}

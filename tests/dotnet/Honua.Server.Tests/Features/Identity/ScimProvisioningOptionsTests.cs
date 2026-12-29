// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Identity;
using Honua.Server.Features.Identity.Scim;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Identity;

public sealed class ScimProvisioningOptionsTests
{
    [UnitTest]
    public void EnabledProvisioning_WithoutOidcIssuer_FailsValidation()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Scim:BearerToken"] = "provisioning-secret-at-least-32-characters",
        });

        var act = () => provider.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;

        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("Scim:OidcIssuer");
    }

    [UnitTest]
    public void EnabledProvisioning_WithAbsoluteHttpsIssuer_SucceedsValidation()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Scim:BearerToken"] = "provisioning-secret-at-least-32-characters",
            ["Scim:OidcIssuer"] = "https://issuer.example.com/tenant",
        });

        provider.GetRequiredService<IOptions<ScimProvisioningOptions>>()
            .Value.OidcIssuer.Should().Be("https://issuer.example.com/tenant");
    }

    [UnitTheory]
    [InlineData("short")]
    [InlineData("                               ")]
    public void EnabledProvisioning_WithShortToken_FailsValidation(string token)
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Scim:BearerToken"] = token,
            ["Scim:OidcIssuer"] = "https://issuer.example.com/tenant",
        });

        var act = () => provider.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;

        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("Scim:BearerToken");
    }

    [UnitTheory]
    [InlineData("aws:secretsmanager:prod/honua/scim-bearer-token")]
    [InlineData("env:HONUA_PROD_SCIM_BEARER_TOKEN_1234")]
    [InlineData("azure:keyvault:https://vault.example/secrets/scim")]
    public void EnabledProvisioning_WithUnresolvedSecretReference_FailsValidation(string token)
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Scim:BearerToken"] = token,
            ["Scim:OidcIssuer"] = "https://issuer.example.com/tenant",
        });

        var act = () => provider.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;

        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("secret reference");
    }

    [UnitTest]
    public void EnabledProvisioning_WithSamlSignIn_AcceptsTheSamlIdentityProviderIssuer()
    {
        using var provider = BuildSamlProvisioningProvider("saml:https://idp.example.com/metadata");

        var act = () => provider.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;

        act.Should().NotThrow();
    }

    [UnitTest]
    public void EnabledProvisioning_WithSamlAndOidcSignIn_AcceptsAnOidcIssuer()
    {
        using var provider = BuildSamlProvisioningProvider(
            "https://issuer.example.com",
            services => services.Configure<OidcAuthenticationOptions>(static options => options.Enabled = true));

        var act = () => provider.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;

        act.Should().NotThrow();
    }

    [UnitTheory]
    [InlineData("saml:https://other.example.com/metadata")]
    [InlineData("https://issuer.example.com")]
    public void EnabledProvisioning_WithOnlySamlSignIn_RejectsAnIssuerThatSignsNoUserIn(string issuer)
    {
        using var provider = BuildSamlProvisioningProvider(
            issuer,
            services => services.Configure<OidcAuthenticationOptions>(static options => options.Enabled = false));

        var act = () => provider.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("Saml:IdpEntityId");
    }

    private static ServiceProvider BuildSamlProvisioningProvider(string issuer, Action<IServiceCollection>? configure = null)
        => BuildProvider(
            new Dictionary<string, string?>
            {
                ["Scim:BearerToken"] = "provisioning-secret-at-least-32-characters",
                ["Scim:OidcIssuer"] = issuer,
                ["Saml:Enabled"] = "true",
                ["Saml:EntityId"] = "https://honua.example.com/sp",
                ["Saml:IdpEntityId"] = "https://idp.example.com/metadata",
                ["Saml:AssertionConsumerServiceUrl"] = "https://honua.example.com/sp/saml/acs",
            },
            configure ?? (static services => services.Configure<OidcAuthenticationOptions>(static options => options.Enabled = false)));

    [UnitTest]
    public void EnabledProvisioning_WithSamlIssuerWhileSamlIsDisabled_FailsValidation()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Scim:BearerToken"] = "provisioning-secret-at-least-32-characters",
            ["Scim:OidcIssuer"] = "saml:https://idp.example.com/metadata",
        });

        var act = () => provider.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    private static ServiceProvider BuildProvider(
        Dictionary<string, string?> settings, Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        var services = new ServiceCollection();
        services.AddEnterpriseIdentity(configuration);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }
}

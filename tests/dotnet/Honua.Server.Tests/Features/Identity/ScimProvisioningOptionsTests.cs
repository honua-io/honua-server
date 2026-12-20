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
    [InlineData("saml:https://idp.example.com/metadata", false, true)]
    [InlineData("saml:https://other.example.com/metadata", false, false)]
    [InlineData("https://issuer.example.com", false, false)]
    [InlineData("https://issuer.example.com", true, true)]
    public void EnabledProvisioning_WithSamlSignIn_RequiresAnIssuerThatSignsUsersIn(string issuer, bool oidcEnabled, bool accepted)
    {
        using var provider = BuildProvider(
            new Dictionary<string, string?>
            {
                ["Scim:BearerToken"] = "provisioning-secret-at-least-32-characters",
                ["Scim:OidcIssuer"] = issuer,
                ["Saml:Enabled"] = "true",
                ["Saml:EntityId"] = "https://honua.example.com/sp",
                ["Saml:IdpEntityId"] = "https://idp.example.com/metadata",
                ["Saml:AssertionConsumerServiceUrl"] = "https://honua.example.com/sp/saml/acs",
            },
            services => services.Configure<OidcAuthenticationOptions>(options => options.Enabled = oidcEnabled));

        var act = () => provider.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;

        if (accepted)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("Saml:IdpEntityId");
        }
    }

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

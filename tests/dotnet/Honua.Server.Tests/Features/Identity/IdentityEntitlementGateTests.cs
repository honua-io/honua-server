// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Identity;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.IdentityManagement)]
public sealed class IdentityEntitlementGateTests(IdentityEntitlementGateTests.EntitlementHosts hosts)
    : IClassFixture<IdentityEntitlementGateTests.EntitlementHosts>
{
    private const string ScimToken = "scim-gate-bearer-token-32-characters";

    private static WebAppFixture CreateFixture(string? devGrantEdition)
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("Saml:Enabled", "true");
                builder.UseSetting("Saml:EntityId", "https://honua.example.com/sp");
                builder.UseSetting("Saml:IdpEntityId", "https://idp.example.com/metadata");
                builder.UseSetting("Saml:AssertionConsumerServiceUrl", "https://honua.example.com/sp/saml/acs");
                builder.UseSetting("Scim:BearerToken", ScimToken);
                builder.UseSetting("Scim:OidcIssuer", "https://issuer.example.com");
                if (devGrantEdition is not null)
                {
                    builder.UseSetting("Licensing:DevGrantEdition", devGrantEdition);
                }
            });

    public sealed class EntitlementHosts : IAsyncLifetime
    {
        // The read-only tests in this class share one private host per edition.
        private readonly Lazy<Task<WebAppFixture>> _unlicensed = new(() => StartAsync(null));
        private readonly Lazy<Task<WebAppFixture>> _pro = new(() => StartAsync("Pro"));
        private readonly Lazy<Task<WebAppFixture>> _enterprise = new(() => StartAsync("Enterprise"));

        internal Task<WebAppFixture> UnlicensedAsync() => _unlicensed.Value;

        internal Task<WebAppFixture> ProAsync() => _pro.Value;

        internal Task<WebAppFixture> EnterpriseAsync() => _enterprise.Value;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => Task.WhenAll(
            DisposeHostAsync(_unlicensed),
            DisposeHostAsync(_pro),
            DisposeHostAsync(_enterprise));

        private static async Task DisposeHostAsync(Lazy<Task<WebAppFixture>> host)
        {
            if (host.IsValueCreated && host.Value.IsCompletedSuccessfully)
            {
                var fixture = await host.Value;
                await fixture.DisposeAsync();
            }
        }

        private static async Task<WebAppFixture> StartAsync(string? edition)
        {
            var fixture = CreateFixture(edition);
            try
            {
                await fixture.InitializeAsync();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }
    }

    [IntegrationTest]
    [Endpoint("GET /saml/metadata")]
    public async Task SamlMetadata_WithoutEntitlement_Returns402WithEntitlementDetail()
    {
        var fixture = await hosts.UnlicensedAsync();
        using var client = fixture.CreateClient();
        using var response = await client.GetAsync("/saml/metadata");

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("identity.saml", body);
    }

    [IntegrationTest]
    [Endpoint("GET /saml/metadata")]
    public async Task SamlMetadata_WithProEntitlement_StillReturns402()
    {
        // SAML is Enterprise (ADR-0024 Identity Governance), not Pro: the Pro "no SSO tax"
        // position covers single-provider OIDC only.
        var fixture = await hosts.ProAsync();
        using var client = fixture.CreateClient();
        using var response = await client.GetAsync("/saml/metadata");

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /saml/metadata")]
    public async Task SamlMetadata_WithEnterpriseEntitlement_ReachesEndpoint()
    {
        var fixture = await hosts.EnterpriseAsync();
        using var client = fixture.CreateClient();
        using var response = await client.GetAsync("/saml/metadata");

        // The gate must not fire; the endpoint's own enabled/configured handling takes
        // over from here.
        Assert.NotEqual(HttpStatusCode.PaymentRequired, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users")]
    public async Task ScimUsers_WithoutEntitlement_Returns402EvenWithValidBearer()
    {
        var fixture = await hosts.UnlicensedAsync();
        using var client = fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/scim/v2/Users");
        request.Headers.Add("Authorization", $"Bearer {ScimToken}");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("identity.scim", body);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/Users")]
    public async Task ScimUsers_WithProEntitlement_StillReturns402()
    {
        // SCIM directory provisioning requires Enterprise.
        var fixture = await hosts.ProAsync();
        using var client = fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/scim/v2/Users");
        request.Headers.Add("Authorization", $"Bearer {ScimToken}");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /scim/v2/ServiceProviderConfig")]
    public async Task ScimDiscovery_WithEnterpriseEntitlement_ReachesEndpoint()
    {
        var fixture = await hosts.EnterpriseAsync();
        using var client = fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/scim/v2/ServiceProviderConfig");
        request.Headers.Add("Authorization", $"Bearer {ScimToken}");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

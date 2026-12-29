// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class ClientCertificateBearerCoexistenceTests
{
    private const string AdminPassword = "mtls-bearer-coexistence-admin-key";
    private const string TestSigningKey = "ThisIsATestSigningKeyThatIsLongEnoughForHS256Algorithm!";
    private const string TestIssuer = "https://test-issuer.example.com";
    private const string TestAudience = "test-client-id";
    private const string TrustedProxyIp = "10.0.0.10";
    private const string TrustedCaSubject = "CN=Honua Coexistence Test CA";
    private const string UntrustedCaSubject = "CN=Honua Coexistence Untrusted CA";
    private const string AdminSanUri = "spiffe://honua/prod/admin-cert";
    private const string ViewerSanUri = "spiffe://honua/prod/viewer-cert";
    private const string ForwardedHeaderName = "X-Forwarded-Client-Cert";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    public async Task MtlsEnabled_ModeDisabled_ValidBearerToken_ReturnsOk()
    {
        using var factory = CreateFactory(new CoexistenceFactoryOptions { Mode = "Disabled" });
        using var client = factory.CreateClient();

        using var response = await SendAdminRequestAsync(client, GenerateAdminJwt());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    public async Task MtlsEnabled_ModeOptional_ValidBearerWithoutCertificate_ReturnsOk()
    {
        using var factory = CreateFactory(new CoexistenceFactoryOptions { Mode = "Optional" });
        using var client = factory.CreateClient();

        using var response = await SendAdminRequestAsync(client, GenerateAdminJwt());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    public async Task MtlsEnabled_ModeOptional_ValidBearerWithValidCertificate_ReturnsOk()
    {
        var (trustedCa, trustedLeaf) = ClientCertificateValidationTests.CreateChainedCertificate(
            TrustedCaSubject,
            "CN=admin-client",
            AdminSanUri);
        using var _1 = trustedCa;
        using var _2 = trustedLeaf;
        using var factory = CreateFactory(new CoexistenceFactoryOptions
        {
            Mode = "Optional",
            TrustedCa = trustedCa,
            SanUri = AdminSanUri,
            Role = "admin",
        });
        using var client = factory.CreateClient();

        using var response = await SendAdminRequestAsync(client, GenerateAdminJwt(), trustedLeaf);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    public async Task MtlsEnabled_ModeOptional_ValidBearerWithUntrustedAmbientCertificate_RejectsWith401()
    {
        // Documents current behavior: ClientCertificateEnforcementMiddleware validates any
        // presented certificate before Bearer authentication runs, so an untrusted ambient
        // certificate overrides an otherwise valid admin JWT even in Optional mode.
        var (trustedCa, trustedLeaf) = ClientCertificateValidationTests.CreateChainedCertificate(
            TrustedCaSubject,
            "CN=admin-client",
            AdminSanUri);
        using var _1 = trustedCa;
        using var _2 = trustedLeaf;
        var (untrustedCa, untrustedLeaf) = ClientCertificateValidationTests.CreateChainedCertificate(
            UntrustedCaSubject,
            "CN=ambient-client",
            AdminSanUri);
        using var _3 = untrustedCa;
        using var _4 = untrustedLeaf;
        using var factory = CreateFactory(new CoexistenceFactoryOptions
        {
            Mode = "Optional",
            TrustedCa = trustedCa,
            SanUri = AdminSanUri,
            Role = "admin",
        });
        using var client = factory.CreateClient();

        using var response = await SendAdminRequestAsync(client, GenerateAdminJwt(), untrustedLeaf);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("code").GetString().Should().Be("client_certificate_untrusted_issuer");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    public async Task MtlsEnabled_ModeRequiredForAdmin_ValidBearerWithoutCertificate_RejectsWith401()
    {
        using var factory = CreateFactory(new CoexistenceFactoryOptions { Mode = "RequiredForAdmin" });
        using var client = factory.CreateClient();

        using var response = await SendAdminRequestAsync(client, GenerateAdminJwt());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("code").GetString().Should().Be("client_certificate_missing");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    public async Task MtlsEnabled_ModeRequiredForAdmin_ValidBearerWithNonAdminCertificate_RejectsWith403()
    {
        // Documents current behavior: in RequiredForAdmin mode, the enforcement middleware
        // checks the client-certificate principal's admin role before Bearer authentication
        // runs, so a valid viewer certificate plus a valid admin JWT still receives 403.
        var (trustedCa, trustedLeaf) = ClientCertificateValidationTests.CreateChainedCertificate(
            TrustedCaSubject,
            "CN=viewer-client",
            ViewerSanUri);
        using var _1 = trustedCa;
        using var _2 = trustedLeaf;
        using var factory = CreateFactory(new CoexistenceFactoryOptions
        {
            Mode = "RequiredForAdmin",
            TrustedCa = trustedCa,
            SanUri = ViewerSanUri,
            Role = "viewer",
        });
        using var client = factory.CreateClient();

        using var response = await SendAdminRequestAsync(client, GenerateAdminJwt(), trustedLeaf);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("code").GetString().Should().Be("client_certificate_insufficient_rbac");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    public async Task MtlsEnabled_ModeRequiredForAdmin_ValidBearerWithAdminCertificate_ReturnsOk()
    {
        var (trustedCa, trustedLeaf) = ClientCertificateValidationTests.CreateChainedCertificate(
            TrustedCaSubject,
            "CN=admin-client",
            AdminSanUri);
        using var _1 = trustedCa;
        using var _2 = trustedLeaf;
        using var factory = CreateFactory(new CoexistenceFactoryOptions
        {
            Mode = "RequiredForAdmin",
            TrustedCa = trustedCa,
            SanUri = AdminSanUri,
            Role = "admin",
        });
        using var client = factory.CreateClient();

        using var response = await SendAdminRequestAsync(client, GenerateAdminJwt(), trustedLeaf);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<HttpResponseMessage> SendAdminRequestAsync(
        HttpClient client,
        string bearerToken,
        X509Certificate2? forwardedCertificate = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/version");
        request.Headers.Add("Authorization", $"Bearer {bearerToken}");
        if (forwardedCertificate is not null)
        {
            request.Headers.Add(ForwardedHeaderName, Convert.ToBase64String(forwardedCertificate.RawData));
        }

        return await client.SendAsync(request);
    }

    private sealed record CoexistenceFactoryOptions
    {
        public required string Mode { get; init; }

        public X509Certificate2? TrustedCa { get; init; }

        public string? SanUri { get; init; }

        public string? Role { get; init; }
    }

    private static WebApplicationFactory<Program> CreateFactory(CoexistenceFactoryOptions options)
    {
        var values = BuildFactorySettings(options);
        return new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            foreach (var pair in values)
            {
                builder.UseSetting(pair.Key, pair.Value);
            }

            builder.ConfigureAppConfiguration((_, configBuilder) =>
                configBuilder.AddInMemoryCollection(values));

            builder.ConfigureServices(services =>
                services.AddTransient<IStartupFilter, TrustedProxyRemoteIpStartupFilter>());
        });
    }

    private static Dictionary<string, string?> BuildFactorySettings(CoexistenceFactoryOptions options)
    {
        var values = new Dictionary<string, string?>
        {
            ["HONUA_DEV_AUTH"] = "false",
            ["HONUA_ADMIN_PASSWORD"] = AdminPassword,
            ["Oidc:Enabled"] = "true",
            ["Oidc:Generic:Enabled"] = "true",
            ["Oidc:Generic:Authority"] = TestIssuer,
            ["Oidc:Generic:ClientId"] = TestAudience,
            ["Oidc:ClaimsMapping:RoleClaimType"] = ClaimTypes.Role,
            ["Oidc:AdminRoles:0"] = "admin",
            ["Oidc:AdminRoles:1"] = "administrator",
            ["Oidc:TokenValidation:SymmetricSigningKey"] = TestSigningKey,
            ["Oidc:TokenValidation:EnableTokenReplayProtection"] = "false",
            ["Capabilities:Experimental:Enabled"] = "false",
            ["Capabilities:Experimental:security.mtls:Enabled"] = "true",
            ["Authentication:ClientCertificates:Mode"] = options.Mode,
            ["Authentication:ClientCertificates:EnvironmentId"] = "prod",
            ["Authentication:ClientCertificates:ForwardedCertificate:Enabled"] = "true",
            ["Authentication:ClientCertificates:ForwardedCertificate:HeaderName"] = ForwardedHeaderName,
            ["Authentication:ClientCertificates:ForwardedCertificate:Encoding"] = "Base64Der",
            ["Authentication:ClientCertificates:ForwardedCertificate:TrustedProxyNetworks:0"] = TrustedProxyIp,
        };
        AddTrustProfileSettings(values, options);
        return values;
    }

    private static void AddTrustProfileSettings(
        Dictionary<string, string?> values,
        CoexistenceFactoryOptions options)
    {
        if (options.TrustedCa is null || options.SanUri is null || options.Role is null)
        {
            return;
        }

        values["Authentication:ClientCertificates:TrustProfiles:0:ProfileId"] = "prod-coexistence";
        values["Authentication:ClientCertificates:TrustProfiles:0:EnvironmentId"] = "prod";
        values["Authentication:ClientCertificates:TrustProfiles:0:Enabled"] = "true";
        values["Authentication:ClientCertificates:TrustProfiles:0:AcceptedIssuerSubjects:0"] = options.TrustedCa.Subject;
        values["Authentication:ClientCertificates:TrustProfiles:0:CustomTrustAnchorCertificates:0"] = options.TrustedCa.ExportCertificatePem();
        values["Authentication:ClientCertificates:TrustProfiles:0:RequireChainTrust"] = "true";
        values["Authentication:ClientCertificates:TrustProfiles:0:RequireClientAuthenticationEku"] = "true";
        values["Authentication:ClientCertificates:TrustProfiles:0:AllowedSanTypes:0"] = "SanUri";
        values["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:MappingId"] = "mapped-principal";
        values["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:MatchType"] = "SanUri";
        values["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:MatchValue"] = options.SanUri;
        values["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:PrincipalId"] = $"cert-{options.Role}";
        values["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:DisplayName"] = $"Cert {options.Role}";
        values["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:Roles:0"] = options.Role;
    }

    private static string GenerateAdminJwt()
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new List<Claim>
        {
            new("sub", "bearer-admin"),
            new("name", "Bearer Admin"),
            new("email", "admin@example.com"),
            new("roles", "admin"),
            new(ClaimTypes.Role, "admin"),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };

        var token = new JwtSecurityToken(
            issuer: TestIssuer,
            audience: TestAudience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(60),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class TrustedProxyRemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            => app =>
            {
                app.Use((context, nextMiddleware) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Parse(TrustedProxyIp);
                    return nextMiddleware(context);
                });
                next(app);
            };
    }
}

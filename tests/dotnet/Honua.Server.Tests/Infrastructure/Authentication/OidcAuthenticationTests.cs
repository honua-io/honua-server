// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.Server.Tests;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Xunit.Abstractions;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[Collection("Database.OidcAuthentication")]
[Protocol(TestProtocols.Admin, TestProtocols.Health, TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public class OidcAuthenticationTests : IClassFixture<OidcAuthenticationTests.BearerHost>
{
    private const string TestConnectionEncryptionMasterKey = "AuthTestsConnectionMasterKey-123456";
    private const string TestAdminPassword = "TestAdminPassword123!";
    private readonly ITestOutputHelper _output;
    private readonly DatabaseFixtureAdapter _database;
    private readonly BearerHost _bearerHost;
    private const string TestSigningKey = "ThisIsATestSigningKeyThatIsLongEnoughForHS256Algorithm!";
    private const string TestIssuer = "https://test-issuer.example.com";
    private const string TestAudience = "test-client-id";

    public OidcAuthenticationTests(DatabaseFixtureAdapter database, BearerHost bearerHost, ITestOutputHelper output)
    {
        _database = database;
        _bearerHost = bearerHost;
        _output = output;
    }

    public sealed class BearerHost : IDisposable
    {
        private WebApplicationFactory<Program>? _factory;

        internal HttpClient CreateClient(Func<WebApplicationFactory<Program>> create)
        {
            // xUnit serializes this collection; clients and request headers remain case-local.
            _factory ??= create();
            return _factory.CreateClient();
        }

        public void Dispose() => _factory?.Dispose();
    }

    private WebApplicationFactory<Program> CreateOidcTestFactory(
        Action<IWebHostBuilder>? configure = null,
        Dictionary<string, string?>? oidcSettings = null,
        string environmentName = "Test")
    {
        return TestWebApplicationFactory.CreateForEnvironment(environmentName)
            .WithWebHostBuilder(builder =>
            {
                configure?.Invoke(builder);

                if (oidcSettings != null)
                {
                    foreach (var setting in oidcSettings)
                    {
                        builder.UseSetting(setting.Key, setting.Value);
                    }
                }

                if (string.IsNullOrWhiteSpace(builder.GetSetting(WebHostDefaults.EnvironmentKey)))
                {
                    builder.UseEnvironment("Test");
                }

                builder.ConfigureAppConfiguration((context, configBuilder) =>
                {
                    var settings = new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = TestPostgresConnectionString,
                        ["ConnectionStrings:honua"] = TestPostgresConnectionString,
                        ["Security:ConnectionEncryption:MasterKey"] = TestConnectionEncryptionMasterKey,
                        ["HONUA_DEV_AUTH"] = "false"
                    };

                    if (oidcSettings != null)
                    {
                        foreach (var setting in oidcSettings)
                        {
                            settings[setting.Key] = setting.Value;
                        }
                    }

                    var configuredAdminPassword = builder.GetSetting("HONUA_ADMIN_PASSWORD");
                    if (!string.IsNullOrWhiteSpace(configuredAdminPassword))
                    {
                        settings["HONUA_ADMIN_PASSWORD"] = configuredAdminPassword;
                    }

                    var devAuth = builder.GetSetting("HONUA_DEV_AUTH");
                    if (!string.IsNullOrWhiteSpace(devAuth))
                    {
                        settings["HONUA_DEV_AUTH"] = devAuth;
                    }

                    var basicCompat = builder.GetSetting("HONUA_ENABLE_BASIC_AUTH_COMPAT");
                    if (!string.IsNullOrWhiteSpace(basicCompat))
                    {
                        settings["HONUA_ENABLE_BASIC_AUTH_COMPAT"] = basicCompat;
                    }

                    var requireHttps = builder.GetSetting("HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH");
                    if (!string.IsNullOrWhiteSpace(requireHttps))
                    {
                        settings["HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH"] = requireHttps;
                    }

                    configBuilder.AddInMemoryCollection(settings);
                });

                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDatabaseCompatibilityChecker>();
                    services.AddSingleton<IDatabaseCompatibilityChecker, AlwaysCompatibleDatabaseCompatibilityChecker>();

                    // Remove the real PostgreSQL services. IAdoNetDatabaseConnectionProvider is
                    // registered (ADR-0046) as a cast-factory that forwards to whatever
                    // IDatabaseConnectionProvider resolves to, so it must be removed alongside it —
                    // otherwise it dangles, pointing at a removed dependency, and any boot-time
                    // resolution (e.g. the Postgres replica/version/session services) throws.
                    services.RemoveAll<Npgsql.NpgsqlDataSource>();
                    services.RemoveAll<IDatabaseConnectionProvider>();
                    services.RemoveAll<IAdoNetDatabaseConnectionProvider>();
                    services.AddSingleton(_ => NpgsqlDataSource.Create(TestPostgresConnectionString));

                    // Add mock implementations
                    services.AddScoped<TestFeatureStore>();
                    services.AddScoped<IFeatureReader>(provider => provider.GetRequiredService<TestFeatureStore>());
                    services.AddScoped<IFeatureWriter>(provider => provider.GetRequiredService<TestFeatureStore>());
                    services.AddScoped<ITileProvider>(provider => provider.GetRequiredService<TestFeatureStore>());
                    services.AddScoped<IRelationshipStore>(provider => provider.GetRequiredService<TestFeatureStore>());
                    services.AddScoped<IStreamingFeatureStore>(provider => provider.GetRequiredService<TestFeatureStore>());
                    AddFeatureServerMetadataV2Graph(services);
                });
            });
    }

    private string TestPostgresConnectionString => _database.ConnectionString;

    private static ServiceProvider EnterpriseEntitledServices()
        => new ServiceCollection()
            .AddSingleton<Honua.Core.Features.Licensing.Abstractions.ILicenseEntitlementService>(
                new Honua.TestKit.Helpers.TestLicenseEntitlementService(Honua.Core.Features.Licensing.Domain.HonuaEdition.Enterprise))
            .BuildServiceProvider();


    private static void AddFeatureServerMetadataV2Graph(IServiceCollection services)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService(
                "svc-test-feature",
                "test",
                protocols: [ServiceProtocols.FeatureServer])
            .AddResource(
                "res-layer-0",
                "Test Layer",
                fields:
                [
                    new MetadataV2Field
                    {
                        Name = "objectid",
                        Type = MetadataV2FieldType.Integer,
                        Nullable = false,
                        SemanticRoles = ["id.primary"],
                    },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field
                    {
                        Name = "shape",
                        Type = MetadataV2FieldType.Geometry,
                        Nullable = true,
                        Editable = false,
                        SemanticRoles = ["geometry.primary"],
                    },
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point,
                    PrimaryGeometryField = "shape",
                    SupportedCrs = [MetadataV2SpatialReference.Wgs84],
                })
            .AddStorageBinding("binding-layer-0", "res-layer-0", "features:0", storageLayerId: 0)
            .AddPublication(
                id: "pub-layer-0",
                serviceId: "svc-test-feature",
                resourceId: "res-layer-0",
                layerIndex: 0,
                storageBindingId: "binding-layer-0",
                serviceLocalId: "0",
                publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .Build();

        services.RemoveAll<IMetadataV2GraphProvider>();
        services.AddSingleton<IMetadataV2GraphProvider>(_ => new TestMetadataV2GraphProvider(graph));
    }

    private sealed class AlwaysCompatibleDatabaseCompatibilityChecker : IDatabaseCompatibilityChecker
    {
        public Task<DatabaseCompatibilityResult> CheckCompatibilityAsync(
            string connectionString,
            CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseCompatibilityResult.Compatible(
                "PostgreSQL test",
                "3.6.2",
                "3.6.2",
                ["postgis", "postgis_raster"]));
    }

    private static Dictionary<string, string?> CreateEnabledOidcSettings(Dictionary<string, string?>? additionalSettings = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Oidc:Enabled"] = "true",
            ["Oidc:Generic:Enabled"] = "true",
            ["Oidc:Generic:Authority"] = TestIssuer,
            ["Oidc:Generic:ClientId"] = TestAudience,
            ["Oidc:ClaimsMapping:RoleClaimType"] = ClaimTypes.Role,
            ["Oidc:AdminRoles:0"] = "admin",
            ["Oidc:AdminRoles:1"] = "administrator",
            ["Oidc:TokenValidation:SymmetricSigningKey"] = TestSigningKey,
            ["Oidc:TokenValidation:EnableTokenReplayProtection"] = "false",
            ["HONUA_ADMIN_PASSWORD"] = TestAdminPassword,
            ["HONUA_DEV_AUTH"] = "false"
        };

        if (additionalSettings != null)
        {
            foreach (var pair in additionalSettings)
            {
                settings[pair.Key] = pair.Value;
            }
        }

        return settings;
    }

    private static string GenerateTestJwtToken(
        string? userId = "test-user-id",
        string name = "Test User",
        string email = "test@example.com",
        string[]? roles = null,
        string issuer = TestIssuer,
        string audience = TestAudience,
        int expiresInMinutes = 60,
        string? tenantId = null,
        Claim[]? extraClaims = null)
    {
        var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new("name", name),
            new("email", email),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        if (userId is not null)
        {
            claims.Add(new Claim("sub", userId));
        }

        if (extraClaims is not null)
        {
            claims.AddRange(extraClaims);
        }

        if (roles != null)
        {
            foreach (var role in roles)
            {
                claims.Add(new Claim("roles", role));
                claims.Add(new Claim(ClaimTypes.Role, role));
            }
        }

        if (tenantId is not null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(expiresInMinutes),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    #region OIDC Configuration Tests

    [UnitTest]
    public void OidcOptions_DefaultConfiguration_HasExpectedDefaults()
    {
        // Arrange
        var options = new OidcAuthenticationOptions();

        // Assert - verify default values
        Assert.False(options.Enabled);
        Assert.True(options.RequireHttps);
        Assert.Equal("user", options.DefaultRole);
        Assert.Contains("admin", options.AdminRoles);
        Assert.Contains("administrator", options.AdminRoles);
    }

    [UnitTest]
    public void AzureAdOptions_ValidConfiguration_IsValidReturnsTrue()
    {
        // Arrange
        var options = new AzureAdProviderOptions
        {
            Enabled = true,
            TenantId = "test-tenant-id",
            ClientId = "test-client-id",
            ClientSecret = "test-secret"
        };

        // Assert
        Assert.True(options.IsValid);
    }

    [UnitTest]
    public void AzureAdOptions_MissingTenantId_IsValidReturnsFalse()
    {
        // Arrange
        var options = new AzureAdProviderOptions
        {
            Enabled = true,
            TenantId = null,
            ClientId = "test-client-id"
        };

        // Assert
        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void AzureAdOptions_MissingClientId_IsValidReturnsFalse()
    {
        // Arrange
        var options = new AzureAdProviderOptions
        {
            Enabled = true,
            TenantId = "test-tenant-id",
            ClientId = null
        };

        // Assert
        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void AzureAdOptions_Disabled_IsValidReturnsFalse()
    {
        // Arrange
        var options = new AzureAdProviderOptions
        {
            Enabled = false,
            TenantId = "test-tenant-id",
            ClientId = "test-client-id"
        };

        // Assert
        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void GoogleOptions_ValidConfiguration_IsValidReturnsTrue()
    {
        // Arrange
        var options = new GoogleProviderOptions
        {
            Enabled = true,
            ClientId = "test-client-id",
            ClientSecret = "test-secret"
        };

        // Assert
        Assert.True(options.IsValid);
    }

    [UnitTest]
    public void GoogleOptions_MissingClientSecret_IsValidReturnsFalse()
    {
        // Arrange
        var options = new GoogleProviderOptions
        {
            Enabled = true,
            ClientId = "test-client-id",
            ClientSecret = null
        };

        // Assert
        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void GenericOidcOptions_ValidConfiguration_IsValidReturnsTrue()
    {
        // Arrange
        var options = new GenericOidcProviderOptions
        {
            Enabled = true,
            Authority = "https://identity.example.com",
            ClientId = "test-client-id"
        };

        // Assert
        Assert.True(options.IsValid);
    }

    [UnitTest]
    public void GenericOidcOptions_MissingAuthority_IsValidReturnsFalse()
    {
        // Arrange
        var options = new GenericOidcProviderOptions
        {
            Enabled = true,
            Authority = null,
            ClientId = "test-client-id"
        };

        // Assert
        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void GenericOidcOptions_EmptyAuthority_IsValidReturnsFalse()
    {
        // Arrange
        var options = new GenericOidcProviderOptions
        {
            Enabled = true,
            Authority = "",
            ClientId = "test-client-id"
        };

        // Assert
        Assert.False(options.IsValid);
    }

    #region Okta Options Tests

    [UnitTest]
    public void OktaOptions_ValidConfiguration_IsValidReturnsTrue()
    {
        var options = new OktaProviderOptions
        {
            Enabled = true,
            OrgUrl = "dev-12345.okta.com",
            ClientId = "0oa1b2c3d4e5f6g7h8i9"
        };

        Assert.True(options.IsValid);
    }

    [UnitTest]
    public void OktaOptions_MissingOrgUrl_IsValidReturnsFalse()
    {
        var options = new OktaProviderOptions
        {
            Enabled = true,
            OrgUrl = null,
            ClientId = "0oa1b2c3d4e5f6g7h8i9"
        };

        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void OktaOptions_Disabled_IsValidReturnsFalse()
    {
        var options = new OktaProviderOptions
        {
            Enabled = false,
            OrgUrl = "dev-12345.okta.com",
            ClientId = "0oa1b2c3d4e5f6g7h8i9"
        };

        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void OktaOptions_GetAuthority_DefaultAuthServer_ReturnsCorrectUrl()
    {
        var options = new OktaProviderOptions
        {
            OrgUrl = "dev-12345.okta.com",
            AuthorizationServerId = "default"
        };

        Assert.Equal("https://dev-12345.okta.com/oauth2/default", options.GetAuthority());
    }

    [UnitTest]
    public void OktaOptions_GetAuthority_CustomAuthServer_ReturnsCorrectUrl()
    {
        var options = new OktaProviderOptions
        {
            OrgUrl = "myorg.okta.com",
            AuthorizationServerId = "aus1b2c3d4e5f6g7h"
        };

        Assert.Equal("https://myorg.okta.com/oauth2/aus1b2c3d4e5f6g7h", options.GetAuthority());
    }

    #endregion

    #region Auth0 Options Tests

    [UnitTest]
    public void Auth0Options_ValidConfiguration_IsValidReturnsTrue()
    {
        var options = new Auth0ProviderOptions
        {
            Enabled = true,
            Domain = "myapp.us.auth0.com",
            ClientId = "abc123def456"
        };

        Assert.True(options.IsValid);
    }

    [UnitTest]
    public void Auth0Options_MissingDomain_IsValidReturnsFalse()
    {
        var options = new Auth0ProviderOptions
        {
            Enabled = true,
            Domain = null,
            ClientId = "abc123def456"
        };

        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void Auth0Options_Disabled_IsValidReturnsFalse()
    {
        var options = new Auth0ProviderOptions
        {
            Enabled = false,
            Domain = "myapp.us.auth0.com",
            ClientId = "abc123def456"
        };

        Assert.False(options.IsValid);
    }

    [UnitTest]
    public void Auth0Options_GetAuthority_ReturnsUrlWithTrailingSlash()
    {
        var options = new Auth0ProviderOptions
        {
            Domain = "myapp.us.auth0.com"
        };

        Assert.Equal("https://myapp.us.auth0.com/", options.GetAuthority());
    }

    #endregion

    #endregion

    #region OIDC Disabled Tests

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcDisabled_ApiKeyStillWorks()
    {
        // Arrange - OIDC disabled, API key enabled
        const string adminPassword = TestAdminPassword;
        var settings = new Dictionary<string, string?>
        {
            ["Oidc:Enabled"] = "false",
            ["HONUA_ADMIN_PASSWORD"] = adminPassword
        };

        using var factory = CreateOidcTestFactory(
            configure: builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", adminPassword);
            },
            oidcSettings: settings,
            environmentName: "Production");
        using var client = factory.CreateClient();

        // Act - Access admin endpoint with API key
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", adminPassword);
        var response = await client.SendAsync(request);

        // Assert - Should allow access
        Assert.NotEqual(401, (int)response.StatusCode);
        _output.WriteLine($"Response status: {response.StatusCode}");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcDisabled_BearerTokenIgnored()
    {
        // Arrange - OIDC disabled
        var settings = new Dictionary<string, string?>
        {
            ["Oidc:Enabled"] = "false"
        };

        using var factory = CreateOidcTestFactory(
            configure: builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);
            },
            oidcSettings: settings,
            environmentName: "Production");
        using var client = factory.CreateClient();

        // Generate a valid-looking JWT token
        var token = GenerateTestJwtToken();

        // Act - Access admin endpoint with Bearer token
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        // Assert - Should deny access (OIDC is disabled)
        Assert.Equal(401, (int)response.StatusCode);
        _output.WriteLine($"Response status: {response.StatusCode}");
    }

    #endregion

    #region OIDC Enabled Bearer Integration Tests

    [IntegrationTest]
    [Endpoint("GET /api/v1/auth/session")]
    public async Task NativeActorSession_UsesAssignedWorkActorAndQualifiesPersonalSignIn()
    {
        const string otherIssuer = "https://other-issuer.example.com";
        const string sessionPath = "/api/v1/auth/session";
        var settings = CreateEnabledOidcSettings(new()
        {
            ["Authentication:PortalCredentialVerifier:UseOidc"] = "true",
            ["Oidc:TokenValidation:ValidIssuers:0"] = otherIssuer,
            ["MultiTenancy:Enabled"] = "true",
        });
        using var factory = CreateOidcTestFactory(
            builder => builder.ConfigureTestServices(services =>
                services.AddSingleton<IStartupFilter, ActorSessionClientIp>()),
            settings);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
        });

        using var anonymous = await client.GetAsync(sessionPath);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.True(anonymous.Headers.CacheControl?.NoStore);

        using var noSubject = await SendAsync(GenerateTestJwtToken(userId: null));
        Assert.Equal(HttpStatusCode.Forbidden, noSubject.StatusCode);
        Assert.True(noSubject.Headers.CacheControl?.NoStore);

        Claim[] human = [new("amr", "mfa")];
        var directToken = GenerateTestJwtToken(extraClaims: human);
        var firstBridgeToken = await IssueBridgeAsync(GenerateTestJwtToken(extraClaims: human));
        var secondBridgeToken = await IssueBridgeAsync(GenerateTestJwtToken(issuer: otherIssuer, extraClaims: human));
        var tenantBridgeToken = await IssueBridgeAsync(GenerateTestJwtToken(tenantId: "crew-north", extraClaims: human));

        using var directResponse = await SendAsync(directToken, firstBridgeToken);
        var direct = await ReadAsync(directResponse);
        Assert.Equal($"bearer:subject:{Uri.EscapeDataString(TestIssuer)}:test-user-id", direct.ActorId);
        Assert.NotNull(direct.PersonalActorId);

        using var firstBridgeResponse = await SendAsync(firstBridgeToken);
        using var secondBridgeResponse = await SendAsync(secondBridgeToken);
        using var tenantBridgeResponse = await SendAsync(tenantBridgeToken);
        var firstBridge = await ReadAsync(firstBridgeResponse);
        var secondBridge = await ReadAsync(secondBridgeResponse);
        var tenantBridge = await ReadAsync(tenantBridgeResponse);
        Assert.Equal("portaltoken:subject:-:test-user-id", firstBridge.ActorId);
        Assert.Equal(firstBridge.ActorId, secondBridge.ActorId);
        Assert.Equal(firstBridge.ActorId, tenantBridge.ActorId);
        Assert.NotNull(firstBridge.PersonalActorId);
        Assert.NotNull(secondBridge.PersonalActorId);
        Assert.NotNull(tenantBridge.PersonalActorId);
        Assert.NotEqual(firstBridge.PersonalActorId, secondBridge.PersonalActorId);
        Assert.NotEqual(firstBridge.PersonalActorId, tenantBridge.PersonalActorId);
        Assert.EndsWith(":tenant:crew-north", tenantBridge.PersonalActorId, StringComparison.Ordinal);

        Claim[] machine = [new("amr", "mfa"), new("gty", "client-credentials")];
        using var machineResponse = await SendAsync(await IssueBridgeAsync(GenerateTestJwtToken(extraClaims: machine)));
        Assert.Null((await ReadAsync(machineResponse)).PersonalActorId);

        using var administratorResponse = await SendAsync(GenerateTestJwtToken(roles: ["admin"], extraClaims: human));
        Assert.Null((await ReadAsync(administratorResponse)).PersonalActorId);

        using var sharedKeyRequest = new HttpRequestMessage(HttpMethod.Get, sessionPath);
        sharedKeyRequest.Headers.Add("X-API-Key", TestAdminPassword);
        using var sharedKeyResponse = await client.SendAsync(sharedKeyRequest);
        // A shared root key may be rejected entirely when it has no durable key ID.
        if (sharedKeyResponse.IsSuccessStatusCode)
        {
            Assert.Null((await ReadAsync(sharedKeyResponse)).PersonalActorId);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Forbidden, sharedKeyResponse.StatusCode);
            Assert.True(sharedKeyResponse.Headers.CacheControl?.NoStore);
        }

        async Task<HttpResponseMessage> SendAsync(string bearer, string? secondaryBearer = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, sessionPath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (secondaryBearer is not null)
            {
                request.Headers.Add("X-Esri-Authorization", $"Bearer {secondaryBearer}");
            }

            return await client.SendAsync(request);
        }

        async Task<string> IssueBridgeAsync(string jwt)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "typed-sign-in-name",
                ["password"] = jwt,
                ["client"] = "requestip",
                ["f"] = "json",
            });
            using var response = await client.PostAsync("/sharing/rest/generateToken", form);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.TryGetProperty("token", out var token), json.RootElement.GetRawText());
            return token.GetString()!;
        }

        static async Task<(string ActorId, string? PersonalActorId)> ReadAsync(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var personal = root.TryGetProperty("personalActorId", out var value) ? value.GetString() : null;
            return (root.GetProperty("actorId").GetString()!, personal);
        }
    }

    private sealed class ActorSessionClientIp : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            => app =>
            {
                app.Use(async (context, middleware) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                    await middleware(context);
                });
                next(app);
            };
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcEnabled_ValidBearerToken_AllowsAccess()
    {
        // Arrange
        using var client = _bearerHost.CreateClient(
            () => CreateOidcTestFactory(oidcSettings: CreateEnabledOidcSettings()));
        var token = GenerateTestJwtToken(roles: ["admin"], tenantId: "test-tenant");

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        if ((int)response.StatusCode == 401)
        {
            _output.WriteLine($"401 response body: {await response.Content.ReadAsStringAsync()}");
            if (response.Headers.TryGetValues("WWW-Authenticate", out var headerValues))
            {
                _output.WriteLine($"WWW-Authenticate: {string.Join(" | ", headerValues)}");
            }
        }

        // Assert - request should pass authz and fail later (for example with 404/500) in this harness
        Assert.NotEqual(401, (int)response.StatusCode);
        Assert.NotEqual(403, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    public async Task AdminEndpoint_MtlsCapabilityDisabled_ValidBearerToken_ReturnsCleanOk()
    {
        // Native mTLS/client-certificate authentication is demoted to
        // experimental and gated behind Capabilities:Experimental:security.mtls:Enabled
        // (default off). Even when an operator has configured
        // Authentication:ClientCertificates:Mode (here RequiredForAdmin, which — before
        // Made the always-on cert-RBAC layer interpose on every admin request
        // regardless of bearer-token validity) but has NOT opted into the experimental
        // capability, the client-certificate scheme/policy-scheme entry/enforcement
        // middleware must not be registered at all, so a valid bearer-token admin request
        // is authenticated by the bearer scheme alone with a clean 200 — no interposed
        // cert-RBAC 403 (the concrete OIDC hardening failure).
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            // The ambient "Test" environment (appsettings.Test.json) turns every
            // experimental capability on by default; override the global switch back off
            // so this test exercises the production default posture.
            ["Capabilities:Experimental:Enabled"] = "false",
            ["Authentication:ClientCertificates:Mode"] = "RequiredForAdmin",
            ["Authentication:ClientCertificates:EnvironmentId"] = "prod",
        });
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["admin"]);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/version");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        if (response.StatusCode != System.Net.HttpStatusCode.OK)
        {
            _output.WriteLine($"Unexpected status {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    [Endpoint("GET /api/v1/admin/capabilities")]
    [Endpoint("GET /api/v1/admin/openapi.json")]
    [Endpoint("GET /.well-known/oauth-protected-resource/mcp")]
    [Endpoint("GET /docs/protocols.openapi.json")]
    [Endpoint("GET /openapi.json")]
    [Endpoint("GET /ogc/features/api")]
    [Endpoint("GET /ogc/coverages/api")]
    [Endpoint("GET /ogc/coverages/openapi.json")]
    [Endpoint("GET /ogc/tiles/openapi.json")]
    [Endpoint("GET /ogc/maps/openapi.json")]
    [Endpoint("GET /ogc/styles/openapi.json")]
    [Endpoint("GET /ogc/processes/openapi.json")]
    [Endpoint("GET /ogc/records/openapi.json")]
    [Endpoint("GET /stac/openapi.json")]
    public void GlobalControlPlaneEndpoints_AreMarkedTenantIndependent()
    {
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            ["ServeApiDocs"] = "true",
        });
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();

        var endpointsByRoute = factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToLookup(endpoint => endpoint.RoutePattern.RawText);

        foreach (var route in new[]
        {
            "/api/v{version:apiVersion}/admin/version",
            "/api/v{version:apiVersion}/admin/capabilities",
            "/api/v{version:apiVersion}/admin/openapi.json",
            "/.well-known/oauth-protected-resource/mcp",
            "/docs/protocols.openapi.json",
            "/openapi.json",
            "/ogc/features/api",
            "/ogc/coverages/api",
            "/ogc/coverages/openapi.json",
            "/ogc/tiles/openapi.json",
            "/ogc/maps/openapi.json",
            "/ogc/styles/openapi.json",
            "/ogc/processes/openapi.json",
            "/ogc/records/openapi.json",
            "/stac/openapi.json"
        })
        {
            var endpoint = Assert.Single(endpointsByRoute[route], endpoint =>
                endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(HttpMethod.Get.Method) == true);
            Assert.NotNull(endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>());
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/auth/config")]
    [Endpoint("POST /oauth/token")]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    [Endpoint("POST /sharing/rest/oauth2/introspect")]
    [Endpoint("GET /saml/metadata")]
    [Endpoint("GET /healthz/live")]
    [Endpoint("GET /healthz/ready")]
    [Endpoint("GET /healthz/metrics")]
    [Endpoint("GET /metrics")]
    [Endpoint("GET /api/v1/metrics/health")]
    [Endpoint("GET /monitoring/health/production")]
    [Endpoint("GET /api/v1/admin/performance/database/query-cache/statistics")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/resources/tracking")]
    [Endpoint("GET /api/v1/admin/tenants")]
    [Endpoint("GET /api/v1/admin/license/status")]
    [Endpoint("GET /api/v1/admin/configuration/discover")]
    [Endpoint("GET /api/v1/admin/features")]
    [Endpoint("GET /api/v1/admin/identity/providers")]
    [Endpoint("GET /api/v1/admin/geocoding/providers")]
    [Endpoint("GET /api/v1/admin/operations/geocoding/providers")]
    [Endpoint("GET /api/v1/admin/geoprocessing/tools/usage-ranking")]
    [Endpoint("POST /api/v1/admin/external-services/discover")]
    [Endpoint("GET /api/v1/admin/federation/sources")]
    [Endpoint("GET /api/v1/admin/observability/errors")]
    [Endpoint("GET /api/v1/admin/observability/logs")]
    [Endpoint("POST /api/v1/admin/geocoding/reference-data/import")]
    [Endpoint("GET /api/v1/admin/live")]
    [Endpoint("GET /api/v1/admin/operations/streaming/subscribers")]
    [Endpoint("POST /api/mobile/exceptions")]
    [Endpoint("GET /api/v1/admin/api-keys")]
    [Endpoint("GET /api/v1/admin/oauth-clients")]
    [Endpoint("GET /api/v1/admin/oauth-scopes")]
    [Endpoint("GET /api/v1/admin/security/client-certificates/profiles")]
    [Endpoint("GET /api/v1/admin/rate-limits/status")]
    [Endpoint("GET /api/v1/admin/cache/status")]
    [Endpoint("GET /api/v1/admin/operations/cache/health")]
    [Endpoint("GET /api/v1/admin/operations/cache/statistics")]
    [Endpoint("GET /sharing/rest/info")]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/project")]
    public void TenantIndependentAuthAndOperationalRouteFamilies_AreCompletelyMarked()
    {
        var settings = CreateEnabledOidcSettings();
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();

        var routeEndpoints = factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToArray();

        var families = new (string Name, Func<string, bool> Matches)[]
        {
            ("admin authentication", route => route.StartsWith("/api/v{version:apiVersion}/admin/auth", StringComparison.Ordinal)),
            ("mobile authentication", route => route.Equals("/oauth/token", StringComparison.Ordinal)),
            ("Portal OAuth", route => route.StartsWith("/sharing/rest/oauth2/", StringComparison.Ordinal)),
            ("SAML authentication", route => route.StartsWith("/saml/", StringComparison.Ordinal)),
            ("health probes", route => route is "/healthz/live" or "/healthz/ready" or "/healthz/metrics"),
            ("Prometheus", route => route.Equals("/metrics", StringComparison.Ordinal)),
            ("metrics API", route => route.StartsWith("/api/v{version:apiVersion}/metrics/", StringComparison.Ordinal)),
            ("production monitoring", route => route.StartsWith("/monitoring/", StringComparison.Ordinal)),
            ("database performance", route => route.StartsWith("/api/v{version:apiVersion}/admin/performance/database/", StringComparison.Ordinal)),
            ("enhanced performance", route => route.StartsWith("/api/v{version:apiVersion}/admin/performance/enhanced/", StringComparison.Ordinal)),
            ("tenant lifecycle administration", route => route.StartsWith("/api/v{version:apiVersion}/admin/tenants", StringComparison.Ordinal)),
            ("license administration", route => route.StartsWith("/api/v{version:apiVersion}/admin/license", StringComparison.Ordinal)),
            ("configuration discovery", route => route.StartsWith("/api/v{version:apiVersion}/admin/configuration", StringComparison.Ordinal)),
            ("feature overview", route => route.Equals("/api/v{version:apiVersion}/admin/features/", StringComparison.Ordinal)),
            ("identity status", route => route.StartsWith("/api/v{version:apiVersion}/admin/identity", StringComparison.Ordinal)),
            ("geocoding operations", route => route.StartsWith("/api/v{version:apiVersion}/admin/operations/geocoding", StringComparison.Ordinal)),
            ("geoprocessing usage", route => route.StartsWith("/api/v{version:apiVersion}/admin/geoprocessing", StringComparison.Ordinal)),
            ("external service discovery", route => route.StartsWith("/api/v{version:apiVersion}/admin/external-services", StringComparison.Ordinal)),
            ("federation planning", route => route.StartsWith("/api/v{version:apiVersion}/admin/federation/sources", StringComparison.Ordinal)),
            ("streaming operations", route => route.StartsWith("/api/v{version:apiVersion}/admin/operations/streaming", StringComparison.Ordinal)),
            ("mobile exception ingestion", route => route.Equals("/api/mobile/exceptions", StringComparison.Ordinal)),
            ("admin API keys", route => route.StartsWith("/api/v{version:apiVersion}/admin/api-keys", StringComparison.Ordinal)),
            ("OAuth clients", route => route.StartsWith("/api/v{version:apiVersion}/admin/oauth-clients", StringComparison.Ordinal)),
            ("OAuth scopes", route => route.StartsWith("/api/v{version:apiVersion}/admin/oauth-scopes", StringComparison.Ordinal)),
            ("client-certificate trust", route => route.StartsWith("/api/v{version:apiVersion}/admin/security/client-certificates", StringComparison.Ordinal)),
            ("rate-limit policy administration", route => route.StartsWith("/api/v{version:apiVersion}/admin/rate-limits", StringComparison.Ordinal)),
            ("admin realtime hub", route => route.Equals("/api/v1/admin/live", StringComparison.Ordinal)),
            ("stateless GeometryServer", route => route.StartsWith("/rest/services/Utilities/Geometry/GeometryServer/", StringComparison.Ordinal))
        };

        foreach (var (name, endpoints) in families.Select(family =>
                     (family.Name, routeEndpoints
                         .Where(endpoint => family.Matches(endpoint.RoutePattern.RawText ?? string.Empty))
                         .ToArray())))
        {
            Assert.True(endpoints.Length > 0, $"No endpoints were mapped for the {name} family.");
            Assert.All(endpoints, endpoint =>
                Assert.NotNull(endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>()));
        }

        // These route prefixes are shared with tenant/data-backed endpoints, so pin only
        // the deployment-global endpoint mappings rather than exempting the whole prefix.
        var deploymentGlobalMixedEndpoints = new[]
        {
            "Get Geocoding Providers",
            "Get Recent Errors",
            "Get Telemetry Status",
            "Get Migration Status",
            "List Operate Events",
            "List Recent Server Logs",
            "Get Cache Status",
            "Get Cache Health",
            "Get Cache Statistics",
            "ArcGIS Portal Sharing Info"
        }.Select(displayName =>
            Assert.Single(routeEndpoints, endpoint => endpoint.DisplayName == displayName));
        Assert.All(deploymentGlobalMixedEndpoints, endpoint =>
            Assert.NotNull(endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>()));

        var deploymentGlobalGeocodingImport = Assert.Single(routeEndpoints, endpoint =>
            endpoint.RoutePattern.RawText == "/api/v{version:apiVersion}/admin/geocoding/reference-data/import");
        Assert.NotNull(deploymentGlobalGeocodingImport.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>());

        var tenantBackedMixedEndpoints = new[] { "List Audit Log Entries" }
            .Select(displayName =>
                Assert.Single(routeEndpoints, endpoint => endpoint.DisplayName == displayName));
        Assert.All(tenantBackedMixedEndpoints, endpoint =>
            Assert.Null(endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>()));

        var deploymentGlobalCacheInvalidations = new[]
        {
            "/api/v{version:apiVersion}/admin/cache/invalidate",
            "/api/v{version:apiVersion}/admin/operations/cache/invalidate"
        }.Select(route =>
            Assert.Single(routeEndpoints, endpoint => endpoint.RoutePattern.RawText == route));
        Assert.All(deploymentGlobalCacheInvalidations, endpoint =>
            Assert.NotNull(endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>()));

        var markedAdminEndpoints = routeEndpoints.Where(endpoint =>
        {
            var route = endpoint.RoutePattern.RawText ?? string.Empty;
            return endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>() is not null &&
                endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null &&
                (route.StartsWith("/api/v{version:apiVersion}/admin/", StringComparison.Ordinal) ||
                 route.StartsWith("/api/v{version:apiVersion}/metrics/", StringComparison.Ordinal) ||
                 route.StartsWith("/monitoring/", StringComparison.Ordinal) ||
                 route is "/metrics" or "/api/v1/admin/live" or "/api/mobile/exceptions");
        });

        Assert.All(markedAdminEndpoints, endpoint =>
            Assert.Contains(
                endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                authorization => authorization.Policy is AuthenticationExtensions.AdminPolicy
                    or AuthenticationExtensions.OpsReadPolicy));
    }

    [UnitTest]
    public void MapPrometheusEndpoint_PreservesPublicOneParameterOverload()
    {
        var method = typeof(Honua.ServiceDefaults.Extensions).GetMethod(
            nameof(Honua.ServiceDefaults.Extensions.MapPrometheusEndpoint),
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
            binder: null,
            types: [typeof(Microsoft.AspNetCore.Builder.WebApplication)],
            modifiers: null);

        Assert.NotNull(method);
        Assert.Equal(typeof(Microsoft.AspNetCore.Builder.WebApplication), method.ReturnType);
    }

    [IntegrationTest]
    [Endpoint("GET /sharing/rest/oauth2/authorize")]
    [Endpoint("GET /saml/metadata")]
    [Endpoint("GET /healthz/metrics")]
    [Endpoint("GET /metrics")]
    [Endpoint("GET /api/v1/metrics/health")]
    [Endpoint("GET /monitoring/health/production")]
    [Endpoint("GET /api/v1/admin/performance/database/query-cache/statistics")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/resources/tracking")]
    [Endpoint("GET /api/v1/admin/tenants")]
    [Endpoint("GET /api/v1/admin/license/status")]
    [Endpoint("GET /api/v1/admin/license/entitlements")]
    [Endpoint("POST /api/v1/admin/geocoding/reference-data/import")]
    [Endpoint("GET /api/v1/admin/security/client-certificates/profiles")]
    [Endpoint("GET /api/v1/admin/rate-limits/status")]
    [Endpoint("GET /api/v1/admin/cache/status")]
    [Endpoint("GET /api/v1/admin/operations/cache/health")]
    [Endpoint("GET /api/v1/admin/operations/cache/statistics")]
    [Endpoint("GET /sharing/rest/info")]
    public async Task TenantIndependentAuthAndOperationalRoutes_TenantlessValidBearer_ReachHandlers()
    {
        var settings = CreateEnabledOidcSettings();
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["admin"]);

        foreach (var request in new[]
        {
            "/sharing/rest/oauth2/authorize",
            "/saml/metadata",
            "/healthz/metrics",
            "/metrics",
            "/api/v1/metrics/health",
            "/monitoring/health/production",
            "/api/v1/admin/performance/database/query-cache/statistics",
            "/api/v1/admin/performance/enhanced/resources/tracking",
            "/api/v1/admin/tenants",
            "/api/v1/admin/license/status",
            "/api/v1/admin/license/entitlements",
            "/api/v1/admin/security/client-certificates/profiles",
            "/api/v1/admin/rate-limits/status",
            "/api/v1/admin/cache/status",
            "/api/v1/admin/operations/cache/health",
            "/api/v1/admin/operations/cache/statistics",
            "/sharing/rest/info"
        }.Select(route => new HttpRequestMessage(HttpMethod.Get, route)))
        {
            using (request)
            {
                request.Headers.Add("Authorization", $"Bearer {token}");
                var response = await client.SendAsync(request);

                Assert.NotEqual(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.NotEqual(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
            }
        }

        using var importRequest = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/admin/geocoding/reference-data/import");
        importRequest.Headers.Add("Authorization", $"Bearer {token}");
        var importResponse = await client.SendAsync(importRequest);

        Assert.NotEqual(System.Net.HttpStatusCode.Unauthorized, importResponse.StatusCode);
        Assert.NotEqual(System.Net.HttpStatusCode.Forbidden, importResponse.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/tenants")]
    [Endpoint("GET /api/v1/admin/license/status")]
    public async Task DeploymentGlobalAdministration_PreservesAdminAuthorization()
    {
        var settings = CreateEnabledOidcSettings();
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["viewer"]);

        async Task AssertAdminAuthorizationAsync(string route)
        {
            var unauthenticatedResponse = await client.GetAsync(route);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthenticatedResponse.StatusCode);

            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            request.Headers.Add("Authorization", $"Bearer {token}");
            var nonAdminResponse = await client.SendAsync(request);

            Assert.Equal(System.Net.HttpStatusCode.Forbidden, nonAdminResponse.StatusCode);
        }

        await AssertAdminAuthorizationAsync("/api/v1/admin/tenants");
        await AssertAdminAuthorizationAsync("/api/v1/admin/license/status");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/capabilities")]
    [Endpoint("GET /api/v1/admin/openapi.json")]
    [Endpoint("GET /.well-known/oauth-protected-resource/mcp")]
    [Endpoint("GET /docs/protocols.openapi.json")]
    public async Task GlobalDiscoveryEndpoints_OidcEnabled_TenantlessValidBearer_ReturnOk()
    {
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            ["ServeApiDocs"] = "true",
        });
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["admin"]);

        foreach (var route in new[]
        {
            "/api/v1/admin/capabilities",
            "/api/v1/admin/openapi.json",
            "/.well-known/oauth-protected-resource/mcp",
            "/docs/protocols.openapi.json"
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            request.Headers.Add("Authorization", $"Bearer {token}");
            var response = await client.SendAsync(request);

            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                _output.WriteLine($"{route} returned {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }

            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /openapi.json")]
    [Endpoint("GET /ogc/features/api")]
    [Endpoint("GET /ogc/coverages/api")]
    [Endpoint("GET /ogc/coverages/openapi.json")]
    [Endpoint("GET /ogc/tiles/openapi.json")]
    [Endpoint("GET /ogc/maps/openapi.json")]
    [Endpoint("GET /ogc/styles/openapi.json")]
    [Endpoint("GET /ogc/processes/openapi.json")]
    [Endpoint("GET /ogc/records/openapi.json")]
    [Endpoint("GET /stac/openapi.json")]
    public async Task OpenApiDocuments_OidcEnabled_TenantlessValidBearer_ContinuePastTenantResolution()
    {
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            ["ServeApiDocs"] = "true",
        });
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["admin"]);

        foreach (var route in new[]
        {
            "/openapi.json",
            "/ogc/features/api",
            "/ogc/coverages/api",
            "/ogc/coverages/openapi.json",
            "/ogc/tiles/openapi.json",
            "/ogc/maps/openapi.json",
            "/ogc/styles/openapi.json",
            "/ogc/processes/openapi.json",
            "/ogc/records/openapi.json",
            "/stac/openapi.json"
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            request.Headers.Add("Authorization", $"Bearer {token}");
            var response = await client.SendAsync(request);

            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                _output.WriteLine($"{route} returned {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }

            Assert.NotEqual(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.NotEqual(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /docs")]
    public void ApiDocumentationEndpoints_AreMarkedTenantIndependent()
    {
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            ["ServeApiDocs"] = "true",
        });
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();

        var documentationEndpoints = factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/docs", StringComparison.Ordinal) == true)
            .ToArray();

        Assert.NotEmpty(documentationEndpoints);
        Assert.All(documentationEndpoints, endpoint =>
            Assert.NotNull(endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>()));
    }

    [IntegrationTest]
    [Endpoint("GET /docs")]
    public async Task ApiDocumentationEndpoint_OidcEnabled_TenantlessValidBearer_ReturnsOk()
    {
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            ["ServeApiDocs"] = "true",
        });
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["admin"]);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/docs");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        if (response.StatusCode != System.Net.HttpStatusCode.OK)
        {
            _output.WriteLine($"/docs returned {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    [Endpoint("POST /mcp")]
    public async Task AdminEndpoint_OidcEnabled_ReusedBearerToken_IsAdmittedWithinLifetimeButReplaysOnMcpWhenReplayProtectionEnabled()
    {
        // Replay protection must not make an ordinary access token
        // single-use. The token stays reusable on the HTTP API it was first admitted on,
        // and presenting it to another surface (the MCP transport) is still a replay.
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            ["Oidc:TokenValidation:EnableTokenReplayProtection"] = "true"
        });
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();

        await AssertBearerReusableOnHttpApiButReplayedOnMcpAsync(client);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/version")]
    [Endpoint("POST /mcp")]
    public async Task AdminEndpoint_OidcEnabled_DistributedCacheWithoutRedis_FallsBackToMemoryReplayProtection()
    {
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            ["Oidc:TokenValidation:EnableTokenReplayProtection"] = "true"
        });
        using var factory = CreateOidcTestFactory(
            configure: builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDistributedCache>();
                    services.AddDistributedMemoryCache();
                });
            },
            oidcSettings: settings);
        using var client = factory.CreateClient();

        // The memory store still records where the token was admitted: reuse on the HTTP
        // API is admitted and the cross-surface replay is refused.
        await AssertBearerReusableOnHttpApiButReplayedOnMcpAsync(client);
    }

    private static async Task AssertBearerReusableOnHttpApiButReplayedOnMcpAsync(HttpClient client)
    {
        var token = GenerateTestJwtToken(roles: ["admin"]);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/version");
            request.Headers.Add("Authorization", $"Bearer {token}");
            using var response = await client.SendAsync(request);
            Assert.True(
                response.StatusCode == System.Net.HttpStatusCode.OK,
                $"Request {attempt} reusing a still-valid bearer on the HTTP API returned {(int)response.StatusCode}.");
        }

        using (var replay = CreateMcpInitializeRequest(token))
        using (var replayResponse = await client.SendAsync(replay))
        {
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, replayResponse.StatusCode);
        }

        // Negative control: a token never seen before is not refused as a replay on MCP.
        using var fresh = CreateMcpInitializeRequest(GenerateTestJwtToken(roles: ["admin"]));
        using var freshResponse = await client.SendAsync(fresh);
        Assert.NotEqual(System.Net.HttpStatusCode.Unauthorized, freshResponse.StatusCode);
    }

    private static HttpRequestMessage CreateMcpInitializeRequest(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"honua-tests","version":"1.0.0"}}}""",
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("Authorization", $"Bearer {token}");
        return request;
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcEnabled_InvalidIssuerToken_DeniesAccess()
    {
        // Arrange
        using var client = _bearerHost.CreateClient(
            () => CreateOidcTestFactory(oidcSettings: CreateEnabledOidcSettings()));
        var token = GenerateTestJwtToken(roles: ["admin"], issuer: "https://wrong-issuer.example.com");

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        // Assert
        AssertBearerFailureStatusCode(response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcEnabled_InvalidAudienceToken_DeniesAccess()
    {
        // Arrange
        using var client = _bearerHost.CreateClient(
            () => CreateOidcTestFactory(oidcSettings: CreateEnabledOidcSettings()));
        var token = GenerateTestJwtToken(roles: ["admin"], audience: "wrong-audience");

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        // Assert
        AssertBearerFailureStatusCode(response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcEnabled_ExpiredToken_DeniesAccess()
    {
        // Arrange
        using var client = _bearerHost.CreateClient(
            () => CreateOidcTestFactory(oidcSettings: CreateEnabledOidcSettings()));
        var token = GenerateTestJwtToken(roles: ["admin"], expiresInMinutes: -60);

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        // Assert
        AssertBearerFailureStatusCode(response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcEnabled_NonAdminRole_ReturnsForbidden()
    {
        // Arrange
        using var client = _bearerHost.CreateClient(
            () => CreateOidcTestFactory(oidcSettings: CreateEnabledOidcSettings()));
        var token = GenerateTestJwtToken(
            roles: [$"non-admin-{Guid.NewGuid():N}"],
            tenantId: "test-tenant");

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        // Assert - auth succeeds, authorization fails
        Assert.Equal(403, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcEnabled_BearerAndApiKey_BearerTakesPrecedence_WhenInvalid()
    {
        // Arrange
        using var client = _bearerHost.CreateClient(
            () => CreateOidcTestFactory(oidcSettings: CreateEnabledOidcSettings()));
        var invalidBearer = GenerateTestJwtToken(roles: ["admin"], issuer: "https://wrong-issuer.example.com");

        // Act - valid API key is present, but invalid bearer should still fail due bearer precedence
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", TestAdminPassword);
        request.Headers.Add("Authorization", $"Bearer {invalidBearer}");
        var response = await client.SendAsync(request);

        // Assert
        AssertBearerFailureStatusCode(response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OidcEnabled_BearerAndApiKey_BearerTakesPrecedence_WhenValid()
    {
        // Arrange
        using var client = _bearerHost.CreateClient(
            () => CreateOidcTestFactory(oidcSettings: CreateEnabledOidcSettings()));
        var validBearer = GenerateTestJwtToken(roles: ["admin"], tenantId: "test-tenant");

        // Act - invalid API key is present, valid bearer should still succeed
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", "wrong-password");
        request.Headers.Add("Authorization", $"Bearer {validBearer}");
        var response = await client.SendAsync(request);

        if ((int)response.StatusCode == 401)
        {
            _output.WriteLine($"401 response body: {await response.Content.ReadAsStringAsync()}");
            if (response.Headers.TryGetValues("WWW-Authenticate", out var headerValues))
            {
                _output.WriteLine($"WWW-Authenticate: {string.Join(" | ", headerValues)}");
            }
        }

        // Assert
        Assert.NotEqual(401, (int)response.StatusCode);
        Assert.NotEqual(403, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task AdminWriteEndpoint_ApiKeyAuth_AllowsAuthorizationFlow()
    {
        // Arrange
        var settings = CreateEnabledOidcSettings();
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/connections");
        request.Headers.Add("X-API-Key", TestAdminPassword);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);

        // Assert - write endpoint auth passes; downstream validation may still reject payload
        Assert.NotEqual(401, (int)response.StatusCode);
        Assert.NotEqual(403, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task AdminWriteEndpoint_BearerAuth_AllowsAuthorizationFlow()
    {
        // Arrange
        var settings = CreateEnabledOidcSettings();
        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["admin"], tenantId: "test-tenant");

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/connections");
        request.Headers.Add("Authorization", $"Bearer {token}");
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);

        if ((int)response.StatusCode == 401)
        {
            _output.WriteLine($"401 response body: {await response.Content.ReadAsStringAsync()}");
            if (response.Headers.TryGetValues("WWW-Authenticate", out var headerValues))
            {
                _output.WriteLine($"WWW-Authenticate: {string.Join(" | ", headerValues)}");
            }
        }

        // Assert - write endpoint auth passes; downstream validation may still reject payload
        Assert.NotEqual(401, (int)response.StatusCode);
        Assert.NotEqual(403, (int)response.StatusCode);
    }

    #endregion

    #region Claims Transformation Tests

    [UnitTest]
    public void ClaimsMapping_DefaultConfiguration_HasExpectedDefaults()
    {
        // Arrange
        var options = new ClaimsMappingOptions();

        // Assert
        Assert.Equal("name", options.NameClaimType);
        Assert.Equal("roles", options.RoleClaimType);
        Assert.Equal("email", options.EmailClaimType);
        Assert.Equal("sub", options.UserIdClaimType);
        Assert.Empty(options.CustomMappings);
    }

    [UnitTest]
    public async Task ClaimsTransformation_WithValidClaims_TransformsCorrectly()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["admin", "superuser"]
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "user-123"),
            new("name", "Test User"),
            new("email", "test@example.com"),
            new("roles", "admin")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert
        Assert.True(result.IsInRole("admin"));
        Assert.NotNull(result.FindFirst(ClaimTypes.NameIdentifier));
        Assert.Equal("user-123", result.FindFirst(ClaimTypes.NameIdentifier)?.Value);
    }

    [UnitTest]
    public async Task ClaimsTransformation_WithoutRoles_AddsDefaultRole()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "readonly-user",
            AdminRoles = ["admin"]
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "user-456"),
            new("name", "Regular User")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert
        Assert.True(result.IsInRole("readonly-user"));
        Assert.False(result.IsInRole("admin"));
    }

    [UnitTest]
    public async Task ClaimsTransformation_WithAdminRole_GrantsAdminAccess()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["superadmin", "platform-admin"]
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "admin-789"),
            new("name", "Admin User"),
            new("roles", "platform-admin")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert
        Assert.True(result.IsInRole("admin"));
        Assert.True(result.IsInRole("platform-admin"));
    }

    [UnitTest]
    public async Task ClaimsTransformation_ApiKeyAuth_SkipsTransformation()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "oidc-user"
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        // The API-key handler marks the auth_type it mints as framework-owned.
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "admin"),
            new(ClaimTypes.Role, "admin"),
            CanonicalSecurityActor.CreateStampedClaim("auth_type", "admin")
        };
        var identity = new ClaimsIdentity(claims, "ApiKey");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert - should not add default OIDC role
        Assert.False(result.IsInRole("oidc-user"));
        Assert.True(result.IsInRole("admin"));
    }

    [UnitTest]
    public async Task ClaimsTransformation_WithCustomMappings_AppliesCustomClaims()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            ClaimsMapping = new ClaimsMappingOptions
            {
                CustomMappings = new Dictionary<string, string>
                {
                    ["department"] = "user_department",
                    ["employee_id"] = "user_employee_id"
                }
            }
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "user-custom"),
            new("department", "Engineering"),
            new("employee_id", "EMP-12345")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert
        Assert.Equal("Engineering", result.FindFirst("user_department")?.Value);
        Assert.Equal("EMP-12345", result.FindFirst("user_employee_id")?.Value);
    }

    [UnitTest]
    public async Task ClaimsTransformation_WithMultipleRoles_PreservesAllRoles()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["admin"]
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "user-multi"),
            new("roles", "reader"),
            new("roles", "writer"),
            new("roles", "reviewer")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert
        Assert.True(result.IsInRole("reader"));
        Assert.True(result.IsInRole("writer"));
        Assert.True(result.IsInRole("reviewer"));
        Assert.False(result.IsInRole("admin"));
    }

    [UnitTest]
    public async Task ClaimsTransformation_WithSingularJwtRole_PreservesRole()
    {
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["admin"]
        });
        var transformation = new OidcClaimsTransformation(
            oidcOptions,
            new TestLogger<OidcClaimsTransformation>(),
            EnterpriseEntitledServices());
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "singular-role-user"),
            new Claim("role", "editor")
        ], "Bearer"));

        var result = await transformation.TransformAsync(principal);

        Assert.True(result.IsInRole("editor"));
        Assert.Contains(result.FindAll(ClaimTypes.Role), claim => claim.Value == "editor");
    }

    [UnitTest]
    public async Task ClaimsTransformation_UnauthenticatedPrincipal_ReturnsUnchanged()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user"
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var identity = new ClaimsIdentity(); // Not authenticated (no auth type)
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert - should return unchanged
        Assert.False(result.Identity?.IsAuthenticated);
        Assert.False(result.IsInRole("user"));
    }

    [UnitTest]
    public async Task ClaimsTransformation_NormalizesEmailFromUpn()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user"
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        // Azure AD often provides email in UPN claim
        var claims = new List<Claim>
        {
            new("sub", "user-upn"),
            new("upn", "user@contoso.com")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert - email should be extracted from UPN
        Assert.Equal("user@contoso.com", result.FindFirst(ClaimTypes.Email)?.Value);
    }

    [UnitTest]
    public async Task ClaimsTransformation_NormalizesNameFromPreferredUsername()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user"
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        // Some providers use preferred_username instead of name
        var claims = new List<Claim>
        {
            new("sub", "user-preferred"),
            new("preferred_username", "jdoe")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert - name should be extracted from preferred_username
        Assert.Equal("jdoe", result.FindFirst(ClaimTypes.Name)?.Value);
    }

    [UnitTest]
    public async Task ClaimsTransformation_BearerAdditionalRoles_UsesCanonicalRoleIdentity()
    {
        var options = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["deployment-admins"],
            ClaimsMapping = new ClaimsMappingOptions
            {
                AdditionalRoleClaimTypes = ["cognito:groups"]
            }
        });
        var transformation = new OidcClaimsTransformation(
            options, new TestLogger<OidcClaimsTransformation>(), EnterpriseEntitledServices());
        var identity = new ClaimsIdentity(
            [new Claim("sub", "group-user"), new Claim("cognito:groups", "deployment-admins")],
            "Bearer", "name", "roles");
        var principal = new ClaimsPrincipal(identity);

        var result = await transformation.TransformAsync(principal);

        Assert.True(result.IsInRole("admin"));
        Assert.True(result.IsInRole("deployment-admins"));
        Assert.Equal(ClaimTypes.Role, Assert.IsType<ClaimsIdentity>(result.Identity).RoleClaimType);
        var repeated = await transformation.TransformAsync(result);
        Assert.True(repeated.IsInRole("admin"));
        Assert.Single(repeated.FindAll(ClaimTypes.Role), claim => claim.Value == "admin");
    }

    [UnitTest]
    public async Task ClaimsTransformation_OktaGroupsClaim_MappedToRoles_WhenConfigured()
    {
        // Arrange - AdditionalRoleClaimTypes includes "groups" (auto-populated when Okta.RequestGroupsClaim=true)
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["admin"],
            ClaimsMapping = new ClaimsMappingOptions
            {
                AdditionalRoleClaimTypes = ["groups"]
            }
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "okta-user-1"),
            new("groups", "engineering"),
            new("groups", "admin")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert
        Assert.True(result.IsInRole("engineering"));
        Assert.True(result.IsInRole("admin"));
    }

    [UnitTest]
    public async Task ClaimsTransformation_OktaGroupsClaim_NotMapped_WhenNotConfigured()
    {
        // Arrange - AdditionalRoleClaimTypes is empty (RequestGroupsClaim=false)
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["admin"],
            ClaimsMapping = new ClaimsMappingOptions
            {
                AdditionalRoleClaimTypes = []
            }
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "okta-user-2"),
            new("groups", "engineering")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert - groups should NOT be mapped to roles
        Assert.False(result.IsInRole("engineering"));
        Assert.True(result.IsInRole("user")); // default role assigned instead
    }

    [UnitTest]
    public async Task ClaimsTransformation_Auth0NamespacePrefixedRoles_MappedCorrectly()
    {
        // Arrange - Auth0 namespace-prefixed roles
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["admin"],
            ClaimsMapping = new ClaimsMappingOptions
            {
                AdditionalRoleClaimTypes = ["https://myapp.example.com/roles", "https://myapp.example.com/permissions"]
            }
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "auth0|user-1"),
            new("https://myapp.example.com/roles", "admin"),
            new("https://myapp.example.com/roles", "editor"),
            new("https://myapp.example.com/permissions", "read:data")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert
        Assert.True(result.IsInRole("admin"));
        Assert.True(result.IsInRole("editor"));
        Assert.True(result.IsInRole("read:data"));
    }

    [UnitTest]
    public async Task ClaimsTransformation_Auth0PermissionsClaim_MappedToRoles()
    {
        // Arrange
        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            DefaultRole = "user",
            AdminRoles = ["admin"],
            ClaimsMapping = new ClaimsMappingOptions
            {
                AdditionalRoleClaimTypes = ["https://myapp.example.com/permissions"]
            }
        });

        var logger = new TestLogger<OidcClaimsTransformation>();
        var transformation = new OidcClaimsTransformation(oidcOptions, logger, EnterpriseEntitledServices());

        var claims = new List<Claim>
        {
            new("sub", "auth0|user-2"),
            new("https://myapp.example.com/permissions", "write:features"),
            new("https://myapp.example.com/permissions", "delete:features")
        };
        var identity = new ClaimsIdentity(claims, "Bearer");
        var principal = new ClaimsPrincipal(identity);

        // Act
        var result = await transformation.TransformAsync(principal);

        // Assert
        Assert.True(result.IsInRole("write:features"));
        Assert.True(result.IsInRole("delete:features"));
    }

    #endregion

    #region Token Validation Options Tests

    [UnitTest]
    public void TokenValidationOptions_DefaultConfiguration_IsSecure()
    {
        // Arrange
        var options = new TokenValidationOptions();

        // Assert - secure defaults
        Assert.True(options.ValidateIssuer);
        Assert.True(options.ValidateAudience);
        Assert.True(options.ValidateLifetime);
        Assert.True(options.ValidateIssuerSigningKey);
        Assert.Equal(TimeSpan.FromMinutes(5), options.ClockSkew);
    }

    #endregion

    #region Public Endpoints with OIDC Tests

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    public async Task HealthEndpoint_OidcEnabled_StillAccessible()
    {
        // Arrange - OIDC enabled but health should still work
        var settings = new Dictionary<string, string?>
        {
            ["Oidc:Enabled"] = "true",
            ["Oidc:Generic:Enabled"] = "true",
            ["Oidc:Generic:Authority"] = "https://test.example.com",
            ["Oidc:Generic:ClientId"] = "test-client"
        };

        using var factory = CreateOidcTestFactory(
            configure: builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);
            },
            oidcSettings: settings,
            environmentName: "Production");
        using var client = factory.CreateClient();

        // Act - Access public health endpoint
        var response = await client.GetAsync("/healthz/live");

        // Assert - Should always be accessible
        Assert.Equal(200, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task FeatureServerEndpoint_OidcEnabled_RequiresAuthByDefault()
    {
        // Arrange - OIDC enabled with default public read behavior
        var settings = new Dictionary<string, string?>
        {
            ["Oidc:Enabled"] = "true",
            ["Oidc:Generic:Enabled"] = "true",
            ["Oidc:Generic:Authority"] = "https://test.example.com",
            ["Oidc:Generic:ClientId"] = "test-client"
        };

        using var factory = CreateOidcTestFactory(
            configure: builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);
            },
            oidcSettings: settings,
            environmentName: "Production");
        using var client = factory.CreateClient();

        // Act - Access FeatureServer endpoint without auth
        var response = await client.GetAsync("/rest/services/test/FeatureServer");

        // Assert - Should require authentication by default. FeatureServer is a GeoServices
        // REST path, so an auth failure is emitted as the Esri contract: HTTP 200 +
        // {"error":{"code":401|499}}. The helper still fails on a
        // success-shaped body, so it keeps catching a real "unauthenticated read allowed" leak.
        await response.AssertGeoServicesErrorAsync(new[] { 401, 499 });
        _output.WriteLine($"FeatureServer response requires auth: {response.StatusCode}");
    }

    #endregion

    #region Okta/Auth0 JWT Bearer Integration Tests

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_OktaShapedToken_CorrectIssuerFormat_AllowsAccess()
    {
        // Arrange - Okta issuer format: https://{orgUrl}/oauth2/{authServerId}
        const string oktaIssuer = "https://dev-12345.okta.com/oauth2/default";
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            // Disable generic provider and use Okta instead
            ["Oidc:Generic:Enabled"] = "false",
            ["Oidc:Okta:Enabled"] = "true",
            ["Oidc:Okta:OrgUrl"] = "dev-12345.okta.com",
            ["Oidc:Okta:AuthorizationServerId"] = "default",
            ["Oidc:Okta:ClientId"] = TestAudience
        });
        // Override issuer for token validation
        settings["Oidc:TokenValidation:ValidIssuers:0"] = oktaIssuer;

        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["admin"], issuer: oktaIssuer, tenantId: "test-tenant");

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        // Assert
        Assert.NotEqual(401, (int)response.StatusCode);
        Assert.NotEqual(403, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_Auth0ShapedToken_IssuerWithTrailingSlash_AllowsAccess()
    {
        // Arrange - Auth0 issuer format: https://{domain}/ (trailing slash)
        const string auth0Issuer = "https://myapp.us.auth0.com/";
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            // Disable generic provider and use Auth0 instead
            ["Oidc:Generic:Enabled"] = "false",
            ["Oidc:Auth0:Enabled"] = "true",
            ["Oidc:Auth0:Domain"] = "myapp.us.auth0.com",
            ["Oidc:Auth0:ClientId"] = TestAudience
        });
        settings["Oidc:TokenValidation:ValidIssuers:0"] = auth0Issuer;

        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        var token = GenerateTestJwtToken(roles: ["admin"], issuer: auth0Issuer, tenantId: "test-tenant");

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        // Assert
        Assert.NotEqual(401, (int)response.StatusCode);
        Assert.NotEqual(403, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_Auth0TokenWithAudience_DistinctFromClientId_AllowsAccess()
    {
        // Arrange - Auth0 uses separate API audience
        const string auth0Issuer = "https://myapp.us.auth0.com/";
        const string apiAudience = "https://api.myapp.com";
        var settings = CreateEnabledOidcSettings(new Dictionary<string, string?>
        {
            ["Oidc:Generic:Enabled"] = "false",
            ["Oidc:Auth0:Enabled"] = "true",
            ["Oidc:Auth0:Domain"] = "myapp.us.auth0.com",
            ["Oidc:Auth0:ClientId"] = "auth0-client-id",
            ["Oidc:Auth0:Audience"] = apiAudience
        });
        settings["Oidc:TokenValidation:ValidIssuers:0"] = auth0Issuer;

        using var factory = CreateOidcTestFactory(oidcSettings: settings);
        using var client = factory.CreateClient();
        // Token uses the API audience (not the ClientId) as the audience claim
        var token = GenerateTestJwtToken(
            roles: ["admin"],
            issuer: auth0Issuer,
            audience: apiAudience,
            tenantId: "test-tenant");

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await client.SendAsync(request);

        // Assert
        Assert.NotEqual(401, (int)response.StatusCode);
        Assert.NotEqual(403, (int)response.StatusCode);
    }

    #endregion

    private static void AssertBearerFailureStatusCode(System.Net.HttpStatusCode statusCode)
    {
        Assert.True(
            statusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.BadRequest,
            $"Expected Bearer failure status 400/401 but received {(int)statusCode}.");
    }

    private sealed class TestLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        { }
    }
}

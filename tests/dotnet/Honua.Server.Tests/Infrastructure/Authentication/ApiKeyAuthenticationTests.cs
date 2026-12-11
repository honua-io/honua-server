// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Honua.Server.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit.Abstractions;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[Collection("Database")]
[Protocol(TestProtocols.Admin, TestProtocols.Health, TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public class ApiKeyAuthenticationTests
    : IClassFixture<ApiKeyAuthenticationTests.SharedHosts>, IClassFixture<PrivateDatabaseFixtureAdapter>
{
    private const string TestAdminPassword = "TestAdminPassword123!";
    private const string CorrectAdminPassword = "CorrectAdminPassword123!";
    private const string TestBasicPassword = "TestBasicPassword123!";
    private const string TestBasicPriorityPassword = "TestBasicPriority123!";
    private const string CaseSensitiveAdminPassword = "TestPassword123!";
    private static readonly string[] FeatureServerCapabilities = ["Query", "Extract"];
    private static readonly string[] FeatureServerSupportedFormats = ["JSON", "GeoJSON"];
    private readonly ITestOutputHelper _output;
    private readonly PrivateDatabaseFixtureAdapter _database;
    private readonly SharedHosts _sharedHosts;

    public ApiKeyAuthenticationTests(
        PrivateDatabaseFixtureAdapter database,
        SharedHosts sharedHosts,
        ITestOutputHelper output)
    {
        _database = database;
        _sharedHosts = sharedHosts;
        _output = output;
    }

    public sealed class SharedHosts : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, OwnedFactory> _factories = new(StringComparer.Ordinal);

        internal OwnedFactory GetProductionAdminFactory(string connectionString)
            => GetOrCreate(
                "production-admin",
                () => CreateFactory(
                    connectionString,
                    "Production",
                    builder =>
                    {
                        builder.UseEnvironment("Production");
                        builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);
                    }));

        internal OwnedFactory GetProductionBasicHttpsFactory(string connectionString)
            => GetOrCreate(
                "production-basic-https",
                () => CreateFactory(
                    connectionString,
                    "Production",
                    builder =>
                    {
                        builder.UseEnvironment("Production");
                        builder.UseSetting("HONUA_ADMIN_PASSWORD", TestBasicPassword);
                        builder.UseSetting("HONUA_ENABLE_BASIC_AUTH_COMPAT", "true");
                        builder.UseSetting("HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH", "true");
                    }));

        public void Dispose()
        {
            foreach (var factory in _factories.Values)
            {
                factory.Dispose();
            }

            _factories.Clear();
        }

        private OwnedFactory GetOrCreate(string key, Func<OwnedFactory> create)
        {
            lock (_lock)
            {
                if (!_factories.TryGetValue(key, out var factory))
                {
                    factory = create();
                    _factories[key] = factory;
                }

                return factory;
            }
        }
    }

    internal sealed class OwnedFactory : IDisposable
    {
        private readonly TestWebApplicationFactory _baseFactory;
        private readonly WebApplicationFactory<Program> _configuredFactory;

        public OwnedFactory(
            string connectionString,
            string environmentName,
            Action<IWebHostBuilder> configure)
        {
            _baseFactory = environmentName is "Test" or "Development"
                ? TestWebApplicationFactory.CreateForEnvironment(environmentName)
                : TestWebApplicationFactory.CreateWithInProcessTestKeyCustody(connectionString, environmentName: environmentName);
            try
            {
                _configuredFactory = _baseFactory.WithWebHostBuilder(
                    builder => ConfigureBuilder(builder, connectionString, configure));
            }
            catch
            {
                _baseFactory.Dispose();
                throw;
            }
        }

        private static void ConfigureBuilder(
            IWebHostBuilder builder,
            string connectionString,
            Action<IWebHostBuilder> configure)
        {
            // Apply additional test-specific configuration first
            configure?.Invoke(builder);

            // Default to the test environment unless the caller explicitly requested one.
            if (string.IsNullOrWhiteSpace(builder.GetSetting(WebHostDefaults.EnvironmentKey)))
            {
                builder.UseEnvironment("Test");
            }

            // Configure test connection string to avoid connection string errors (must be last)
            builder.ConfigureAppConfiguration((context, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["ConnectionStrings:honua"] = connectionString,
                    ["HONUA_ADMIN_PASSWORD"] = builder.GetSetting("HONUA_ADMIN_PASSWORD"),
                    ["HONUA_DEV_AUTH"] = builder.GetSetting("HONUA_DEV_AUTH"),
                    ["HONUA_DEV_AUTH_ALLOW_BYPASS"] = builder.GetSetting("HONUA_DEV_AUTH_ALLOW_BYPASS"),
                    ["HONUA_ENABLE_BASIC_AUTH_COMPAT"] = builder.GetSetting("HONUA_ENABLE_BASIC_AUTH_COMPAT"),
                    ["HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH"] = builder.GetSetting("HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH"),
                    ["ForwardedHeaders:Enabled"] = builder.GetSetting("ForwardedHeaders:Enabled")
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDatabaseCompatibilityChecker>();
                services.AddSingleton<IDatabaseCompatibilityChecker, AlwaysCompatibleDatabaseCompatibilityChecker>();
                services.RemoveAll<NpgsqlDataSource>();
                services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
            });
        }

        public HttpClient CreateClient() => _configuredFactory.CreateClient();

        public void Dispose()
        {
            // Disposing the base factory disposes its derived configured factory once.
            _baseFactory.Dispose();
        }
    }

    private OwnedFactory CreateTestFactory(
        string environmentName,
        Action<IWebHostBuilder> configure)
        => CreateFactory(TestPostgresConnectionString, environmentName, configure);

    private static OwnedFactory CreateFactory(
        string connectionString,
        string environmentName,
        Action<IWebHostBuilder> configure)
        => new(connectionString, environmentName, configure);

    private static void AddFeatureServerTestServices(
        IServiceCollection services,
        AccessPolicy? servicePolicy = null)
    {
        services.RemoveAll<NpgsqlDataSource>();
        services.RemoveAll<IDatabaseConnectionProvider>();
        services.RemoveAll<IMetadataV2GraphProvider>();
        services.RemoveAll<IMetadataV2GraphStore>();

        var metadataProvider = BuildFeatureServerMetadataProvider(servicePolicy);
        services.AddSingleton(metadataProvider);
        services.AddSingleton<IMetadataV2GraphProvider>(provider =>
            provider.GetRequiredService<TestMetadataV2GraphProvider>());
        services.AddSingleton<IMetadataV2GraphStore>(provider =>
            provider.GetRequiredService<TestMetadataV2GraphProvider>());

        services.AddScoped<TestFeatureStore>();
        services.AddScoped<IFeatureReader>(provider => provider.GetRequiredService<TestFeatureStore>());
        services.AddScoped<IFeatureWriter>(provider => provider.GetRequiredService<TestFeatureStore>());
        services.AddScoped<ITileProvider>(provider => provider.GetRequiredService<TestFeatureStore>());
        services.AddScoped<IRelationshipStore>(provider => provider.GetRequiredService<TestFeatureStore>());
        services.AddScoped<IStreamingFeatureStore>(provider => provider.GetRequiredService<TestFeatureStore>());
    }

    private static TestMetadataV2GraphProvider BuildFeatureServerMetadataProvider(AccessPolicy? servicePolicy)
    {
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["capabilities"] = JsonSerializer.SerializeToElement(FeatureServerCapabilities),
            ["supportedFormats"] = JsonSerializer.SerializeToElement(FeatureServerSupportedFormats)
        };

        return new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-test-layer-0",
                "Test Layer",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, Alias = "Object ID" },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Alias = "Name field", Length = 255 },
                    new MetadataV2Field { Name = "description", Type = MetadataV2FieldType.String, Nullable = true, Alias = "Description", Length = 500 },
                    new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = true, Alias = "Category", Length = 255 },
                    new MetadataV2Field { Name = "timestamp", Type = MetadataV2FieldType.DateTime, Nullable = true, Alias = "Timestamp" }
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point,
                    Bbox = new MetadataV2Bbox
                    {
                        West = -180,
                        South = -90,
                        East = 180,
                        North = 90
                    }
                })
            .AddStorageBinding(
                "binding-test-layer-0",
                "res-test-layer-0",
                "test.layers.0",
                storageLayerId: 0)
            .AddService(
                "svc-test",
                "test",
                protocols: [ServiceProtocols.FeatureServer],
                accessPolicy: servicePolicy,
                options: options)
            .AddPublication(
                "pub-test-layer-0",
                "svc-test",
                "res-test-layer-0",
                layerIndex: 0,
                storageBindingId: "binding-test-layer-0",
                publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .BuildProvider();
    }

    private string TestPostgresConnectionString => _database.ConnectionString;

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

    #region Development Bypass Tests

    // Note: AdminEndpoint_DevelopmentEnvironment_NoPassword_AllowsAccess test removed
    // API keys are now required in development environment

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_DevelopmentBypass_ExplicitlyEnabled_AllowsAccess()
    {
        // Arrange - Explicitly enable development bypass (HONUA_DEV_AUTH + operator ack).
        using var factory = CreateTestFactory("Test", builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "true");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "true");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", "some-password");
        });
        using var client = factory.CreateClient();

        // Act - Access admin endpoint without API key
        var response = await client.GetAsync("/api/v1/admin/connections/test/tables");

        // Assert - Should allow access due to explicit bypass
        Assert.NotEqual(401, (int)response.StatusCode);
        _output.WriteLine($"Response status: {response.StatusCode}");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_DevelopmentBypass_MissingAcknowledgement_RequiresAuth()
    {
        // Arrange - HONUA_DEV_AUTH=true is set but the operator ack flag is absent.
        // Defence-in-depth: the bypass must not activate without both flags.
        using var factory = CreateTestFactory("Test", builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "true");
            // Deliberately omit HONUA_DEV_AUTH_ALLOW_BYPASS
            builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);
        });
        using var client = factory.CreateClient();

        // Act - Access admin endpoint without API key
        var response = await client.GetAsync("/api/v1/admin/connections/test/tables");

        // Assert - Bypass must NOT activate; authentication is required.
        Assert.Equal(401, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_ProductionEnvironment_NoBypass_RequiresAuth()
    {
        // Arrange - Production environment without bypass
        var factory = _sharedHosts.GetProductionAdminFactory(TestPostgresConnectionString);
        using var client = factory.CreateClient();

        // Act - Access admin endpoint without API key
        var response = await client.GetAsync("/api/v1/admin/connections/test/tables");

        // Assert - Should require authentication
        Assert.Equal(401, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public void AdminEndpoint_StagingEnvironment_DevAuthSet_StartupValidationRejects()
    {
        // SECURITY REGRESSION GUARD:
        // The dev-auth bypass must NEVER be configurable in Staging. Startup
        // configuration validation (ConfigurationValidationService) is the
        // first line of defence — setting HONUA_DEV_AUTH=true in a
        // non-relaxed environment must fail to start, before any request can
        // arrive. This is stronger than a request-level 401 check because the
        // misconfiguration never reaches the auth handler at all.
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var factory = CreateTestFactory("Staging", builder =>
            {
                builder.UseEnvironment("Staging");
                builder.UseSetting("HONUA_DEV_AUTH", "true");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "true");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);
            });
            _ = factory.CreateClient();
        });
        Assert.Contains("Configuration validation failed", exception.Message);
    }

    [Fact]
    public void AdminEndpoint_CustomEnvironment_DevAuthSet_StartupValidationRejects()
    {
        // SECURITY REGRESSION GUARD:
        // Custom/unknown environment names (e.g. QA, Preview) must default to
        // enforcing authentication. The dev-auth bypass cannot be configured
        // in any environment other than Development or Test.
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var factory = CreateTestFactory("QA", builder =>
            {
                builder.UseEnvironment("QA");
                builder.UseSetting("HONUA_DEV_AUTH", "true");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "true");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);
            });
            _ = factory.CreateClient();
        });
        Assert.Contains("Configuration validation failed", exception.Message);
    }

    [Fact]
    public void AdminEndpoint_DevelopmentEnvironment_DevAuthSet_StartupValidationRejects()
    {
        // SECURITY REGRESSION GUARD:
        // The bypass is restricted to the Test environment. In Development,
        // HONUA_DEV_AUTH=true is REJECTED at startup — operators must
        // configure HONUA_ADMIN_PASSWORD for development access instead.
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var factory = CreateTestFactory("Development", builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("HONUA_DEV_AUTH", "true");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "true");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);
            });
            _ = factory.CreateClient();
        });
        Assert.Contains("Configuration validation failed", exception.Message);
    }

    #endregion

    #region API Key Authentication Tests

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_ValidApiKey_AllowsAccess()
    {
        // Arrange
        var factory = _sharedHosts.GetProductionAdminFactory(TestPostgresConnectionString);
        using var client = factory.CreateClient();

        // Act - Access admin endpoint with valid API key
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", TestAdminPassword);
        var response = await client.SendAsync(request);

        // Assert - Should allow access (will get 500 due to missing DB, but not 401)
        Assert.NotEqual(401, (int)response.StatusCode);
        _output.WriteLine($"Response status: {response.StatusCode}");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_InvalidApiKey_DeniesAccess()
    {
        // Arrange
        using var factory = CreateTestFactory("Production", builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", CorrectAdminPassword);
        });
        using var client = factory.CreateClient();

        // Act - Access admin endpoint with invalid API key
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", "wrong-password");
        var response = await client.SendAsync(request);

        // Assert - Should deny access
        Assert.Equal(401, (int)response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("API key required", content); // Authentication challenges return generic message
        _output.WriteLine($"Response: {content}");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_EmptyApiKey_DeniesAccess()
    {
        // Arrange
        var factory = _sharedHosts.GetProductionAdminFactory(TestPostgresConnectionString);
        using var client = factory.CreateClient();

        // Act - Access admin endpoint with empty API key
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", "");
        var response = await client.SendAsync(request);

        // Assert - Should deny access
        Assert.Equal(401, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_NoApiKeyHeader_DeniesAccess()
    {
        // Arrange
        var factory = _sharedHosts.GetProductionAdminFactory(TestPostgresConnectionString);
        using var client = factory.CreateClient();

        // Act - Access admin endpoint without API key header
        var response = await client.GetAsync("/api/v1/admin/connections/test/tables");

        // Assert - Should deny access
        Assert.Equal(401, (int)response.StatusCode);
        Assert.True(response.Headers.TryGetValues("WWW-Authenticate", out var challengeHeaders));
        Assert.Contains(challengeHeaders, value => value.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));

        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("API key required", content);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_NoAdminPassword_DeniesAccess()
    {
        // Arrange - Test environment with no admin password configured
        using var factory = CreateTestFactory("Test", builder =>
        {
            builder.UseEnvironment("Test");
            // Don't set HONUA_ADMIN_PASSWORD
        });
        using var client = factory.CreateClient();

        // Act - Access admin endpoint with any API key
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", "any-key");
        var response = await client.SendAsync(request);

        // Assert - Should deny access due to no admin password configured
        Assert.Equal(401, (int)response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("API key required", content);
        Assert.DoesNotContain("not configured", content, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_BasicAuthCompatibilityDisabled_DeniesAccess()
    {
        // Arrange
        const string adminPassword = TestBasicPassword;
        using var factory = CreateTestFactory("Production", builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", adminPassword);
            builder.UseSetting("HONUA_ENABLE_BASIC_AUTH_COMPAT", "false");
        });
        using var client = factory.CreateClient();

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{adminPassword}"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", encoded);
        var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(401, (int)response.StatusCode);
        Assert.True(response.Headers.TryGetValues("WWW-Authenticate", out var challengeHeaders));
        Assert.DoesNotContain(challengeHeaders, value => value.Contains("Basic", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_BasicAuthCompatibilityEnabled_InsecureTransport_DeniesAccess()
    {
        // Arrange
        var factory = _sharedHosts.GetProductionBasicHttpsFactory(TestPostgresConnectionString);
        using var client = factory.CreateClient();

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{TestBasicPassword}"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", encoded);
        var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(401, (int)response.StatusCode);
        Assert.True(response.Headers.TryGetValues("WWW-Authenticate", out var challengeHeaders));
        Assert.Contains(challengeHeaders, value => value.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));
        // Basic is not offered on a transport where Basic credentials are refused.
        Assert.DoesNotContain(challengeHeaders, value => value.Contains("Basic", StringComparison.OrdinalIgnoreCase));
        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("requires HTTPS", content);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_BasicAuthCompatibilityEnabled_ForwardedProtoSpoof_DeniesAccess()
    {
        // Arrange
        var factory = _sharedHosts.GetProductionBasicHttpsFactory(TestPostgresConnectionString);
        using var client = factory.CreateClient();

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{TestBasicPassword}"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", encoded);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(401, (int)response.StatusCode);
        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("requires HTTPS", content);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_BasicAuthCompatibilityEnabled_TrustedForwardedHttps_AllowsAccess()
    {
        const string adminPassword = TestBasicPassword;
        using var factory = CreateTestFactory("Production", builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", adminPassword);
            builder.UseSetting("HONUA_ENABLE_BASIC_AUTH_COMPAT", "true");
            builder.UseSetting("HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH", "true");
            builder.UseSetting("ForwardedHeaders:Enabled", "true");
        });
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{adminPassword}"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", encoded);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        var response = await client.SendAsync(request);

        Assert.NotEqual(401, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_BasicAndApiKeyHeaders_ApiKeyHeaderTakesPrecedence()
    {
        // Arrange
        const string adminPassword = TestBasicPriorityPassword;
        using var factory = CreateTestFactory("Test", builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", adminPassword);
            builder.UseSetting("HONUA_ENABLE_BASIC_AUTH_COMPAT", "true");
            builder.UseSetting("HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH", "false");
        });
        using var client = factory.CreateClient();

        // Act - Use invalid Basic password but valid X-API-Key header
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", adminPassword);
        var basicEncoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:wrong-password"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", basicEncoded);
        var response = await client.SendAsync(request);

        // Assert - X-API-Key should win and authenticate
        Assert.NotEqual(401, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_BasicAuthCompatibilityEnabled_RequireHttpsDisabled_AllowsAccess()
    {
        // Arrange
        const string adminPassword = TestBasicPassword;
        using var factory = CreateTestFactory("Test", builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", adminPassword);
            builder.UseSetting("HONUA_ENABLE_BASIC_AUTH_COMPAT", "true");
            builder.UseSetting("HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH", "false");
        });
        using var client = factory.CreateClient();

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{adminPassword}"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", encoded);
        var response = await client.SendAsync(request);

        // Assert
        Assert.NotEqual(401, (int)response.StatusCode);
    }

    #endregion

    #region Public Endpoint Tests

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    public async Task HealthEndpoint_NoAuth_AlwaysAccessible()
    {
        // Arrange - Production environment with auth required
        var factory = _sharedHosts.GetProductionAdminFactory(TestPostgresConnectionString);
        using var client = factory.CreateClient();

        // Act - Access public health endpoint without API key
        var response = await client.GetAsync("/healthz/live");

        // Assert - Should always be accessible
        Assert.Equal(200, (int)response.StatusCode);
        _output.WriteLine($"Health endpoint accessible without auth: {response.StatusCode}");
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task FeatureServerEndpoint_NoAuth_RequiresAuthByDefault()
    {
        // Arrange - Production environment with auth required and mocked services
        using var factory = CreateTestFactory("Production", builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);

            builder.ConfigureTestServices(services =>
            {
                AddFeatureServerTestServices(services);
            });
        });
        using var client = factory.CreateClient();

        // Act - Access public FeatureServer endpoint without API key
        var response = await client.GetAsync("/rest/services/test/FeatureServer");

        // Assert - Should require authentication by default. FeatureServer is a GeoServices
        // REST path, so an auth failure is emitted as the Esri contract: HTTP 200 +
        // {"error":{"code":401|499}}. The helper still fails on a
        // success-shaped body, so it keeps catching a real "unauthenticated read allowed" leak.
        await response.AssertGeoServicesErrorAsync(new[] { 401, 499 });
        _output.WriteLine($"FeatureServer endpoint requires auth by default: {response.StatusCode}");
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task FeatureServerEndpoint_NoAuth_AllowPublicRead_AllowsAccess()
    {
        // Arrange - Production environment with allow-public enabled and mocked services
        using var factory = CreateTestFactory("Production", builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", TestAdminPassword);

            builder.ConfigureTestServices(services =>
            {
                AddFeatureServerTestServices(
                    services,
                    servicePolicy: new AccessPolicy { AllowAnonymous = true });
            });
        });
        using var client = factory.CreateClient();

        // Act - Access public FeatureServer endpoint without API key
        var response = await client.GetAsync("/rest/services/test/FeatureServer");

        // Assert - Should allow access when public read is enabled
        Assert.NotEqual(401, (int)response.StatusCode);
        _output.WriteLine($"FeatureServer endpoint accessible when public read is enabled: {response.StatusCode}");
    }

    #endregion

    #region Edge Cases

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_CaseSensitiveApiKey_DeniesAccess()
    {
        // Arrange
        using var factory = CreateTestFactory("Production", builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", CaseSensitiveAdminPassword);
        });
        using var client = factory.CreateClient();

        // Act - Use wrong case for API key
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", "testpassword"); // lowercase
        var response = await client.SendAsync(request);

        // Assert - Should deny access (API keys are case-sensitive)
        Assert.Equal(401, (int)response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task AdminEndpoint_SpecialCharactersInApiKey_WorksCorrectly()
    {
        // Arrange
        const string complexPassword = "Test@123!#$%^&*()_+-=[]{}|;:,.<>?";
        using var factory = CreateTestFactory("Production", builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", complexPassword);
        });
        using var client = factory.CreateClient();

        // Act - Use complex password with special characters
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/connections/test/tables");
        request.Headers.Add("X-API-Key", complexPassword);
        var response = await client.SendAsync(request);

        // Assert - Should allow access
        Assert.NotEqual(401, (int)response.StatusCode);
    }

    #endregion
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Console;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class Wave2ConsoleOverhaulEndpointsTests
{
    private const string AdminPassword = "wave2-admin-test-password-1234";

    [Theory]
    [InlineData("view-public", "query")]
    [InlineData("comment", "insert")]
    [InlineData("draft", "update")]
    [InlineData("publish", "approve")]
    [InlineData("manage-roles", "admin")]
    [InlineData("query", "query")]
    [InlineData("read", "query")]
    [InlineData("insert", "insert")]
    [InlineData("update", "update")]
    [InlineData("delete", "delete")]
    [InlineData("export", "export")]
    [InlineData("metadata", "metadata")]
    [InlineData("admin", "admin")]
    [InlineData("approve", "approve")]
    [InlineData("*", "*")]
    public void ConsoleAccess_ToCanonicalOperation_MapsToCanonicalAuthorizationWireNames(string input, string expected)
    {
        ConsoleAccessEndpoints.ToCanonicalOperation(input).Should().Be(expected);
    }

    [Fact]
    public void LocalUserPasswordHasher_HashesVerifiesAndRejectsInvalidInputs()
    {
        var hash1 = LocalUserPasswordHasher.Hash("CorrectHorseBatteryStaple!");
        var hash2 = LocalUserPasswordHasher.Hash("CorrectHorseBatteryStaple!");

        hash1.Should().StartWith("pbkdf2-sha512$");
        hash1.Should().NotBe(hash2, "each hash uses a fresh cryptographic salt");
        LocalUserPasswordHasher.Verify("CorrectHorseBatteryStaple!", hash1).Should().BeTrue();
        LocalUserPasswordHasher.Verify("CorrectHorseBatteryStaple!", hash2).Should().BeTrue();
        LocalUserPasswordHasher.Verify("WrongPassword!", hash1).Should().BeFalse();
        LocalUserPasswordHasher.Verify("CorrectHorseBatteryStaple!", "malformed-hash").Should().BeFalse();
        LocalUserPasswordHasher.Verify(string.Empty, hash1).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/users")]
    [Endpoint("PUT /api/v1/admin/users/{id}/password")]
    [Endpoint("POST /api/v1/admin/auth/session")]
    [Endpoint("GET /api/v1/admin/auth/session")]
    [Endpoint("POST /api/v1/admin/auth/password-token")]
    public async Task LocalUser_CreateResetPasswordAndSignIn_WorksEndToEnd()
    {
        using var host = CreateHost();
        using var adminClient = CreateAdminClient(host.Factory);

        // 1. Create local user with viewer + editor roles.
        using var createResponse = await PostJsonAsync(adminClient, "/api/v1/admin/users", """
        {
            "username": "jane.gis",
            "displayName": "Jane GIS",
            "email": "jane@maui.gov",
            "password": "InitialPassword123!",
            "roles": ["viewer", "editor"]
        }
        """);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        using var createdDoc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        var createdData = createdDoc.RootElement.GetProperty("data");
        createdData.GetProperty("userId").GetString().Should().Be("jane.gis");
        createdData.GetProperty("displayName").GetString().Should().Be("Jane GIS");
        createdData.GetProperty("email").GetString().Should().Be("jane@maui.gov");
        createdData.GetProperty("provisioningSource").GetString().Should().Be("local");
        createdData.GetProperty("isActive").GetBoolean().Should().BeTrue();
        createdData.GetProperty("roles").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(["viewer", "editor"]);

        // 2. Duplicate username and reserved "admin" return 409 Conflict.
        using var dupResponse = await PostJsonAsync(adminClient, "/api/v1/admin/users", """
        { "username": "JANE.GIS", "password": "AnotherPassword123!" }
        """);
        dupResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var reservedResponse = await PostJsonAsync(adminClient, "/api/v1/admin/users", """
        { "username": "admin", "password": "AnotherPassword123!" }
        """);
        reservedResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // 3. Sign in as local user via /api/v1/admin/auth/session (HTTPS + browser CSRF).
        using var userClient = host.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
        });
        await BrowserCsrf.SetHeaderAsync(userClient);
        using var badSignIn = await PostJsonAsync(userClient, "/api/v1/admin/auth/session", """
        { "username": "jane.gis", "password": "WrongPassword123!" }
        """);
        badSignIn.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var goodSignIn = await PostJsonAsync(userClient, "/api/v1/admin/auth/session", """
        { "username": "jane.gis", "password": "InitialPassword123!" }
        """);
        goodSignIn.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var sessionResp = await userClient.GetAsync("/api/v1/admin/auth/session");
        sessionResp.Be200Ok();
        using var sessionDoc = JsonDocument.Parse(await sessionResp.Content.ReadAsStringAsync());
        sessionDoc.RootElement.GetProperty("isAuthenticated").GetBoolean().Should().BeTrue();
        sessionDoc.RootElement.GetProperty("providerKey").GetString().Should().Be("local");
        var claimValues = sessionDoc.RootElement.GetProperty("claims").EnumerateArray()
            .Select(c => (c.GetProperty("type").GetString(), c.GetProperty("value").GetString()))
            .ToArray();
        claimValues.Should().Contain(c => c.Item2 == "jane.gis");
        claimValues.Should().Contain(c => c.Item2 == "editor");

        // 4. Local user can also issue a bearer token via /api/v1/admin/auth/password-token (cookie-free + allowed Origin).
        using var bearerClient = host.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
        });
        bearerClient.DefaultRequestHeaders.Add("Origin", "https://console.example.com");
        using var tokenResp = await PostJsonAsync(bearerClient, "/api/v1/admin/auth/password-token", """
        { "username": "jane.gis", "password": "InitialPassword123!" }
        """);
        tokenResp.Be200Ok();
        using var tokenDoc = JsonDocument.Parse(await tokenResp.Content.ReadAsStringAsync());
        tokenDoc.RootElement.GetProperty("accessToken").GetString().Should().NotBeNullOrWhiteSpace();
        tokenDoc.RootElement.GetProperty("expiresIn").GetInt32().Should().BeGreaterThan(0);

        // 5. Reset password invalidates old password and accepts new password.
        using var resetResp = await PutJsonAsync(adminClient, "/api/v1/admin/users/jane.gis/password", """
        { "password": "RotatedPassword456!" }
        """);
        resetResp.Be200Ok();

        using var postResetClient = host.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
        });
        await BrowserCsrf.SetHeaderAsync(postResetClient);

        using var oldPassAttempt = await PostJsonAsync(postResetClient, "/api/v1/admin/auth/session", """
        { "username": "jane.gis", "password": "InitialPassword123!" }
        """);
        oldPassAttempt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var newPassAttempt = await PostJsonAsync(postResetClient, "/api/v1/admin/auth/session", """
        { "username": "jane.gis", "password": "RotatedPassword456!" }
        """);
        newPassAttempt.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // 6. Built-in admin sign-in (with or without username="admin") still works.
        using var builtInClient = host.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
        });
        await BrowserCsrf.SetHeaderAsync(builtInClient);
        using var builtInSignIn = await PostJsonAsync(builtInClient, "/api/v1/admin/auth/session",
            JsonSerializer.Serialize(new { username = "admin", password = AdminPassword }));
        builtInSignIn.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/security/cors")]
    [Endpoint("PUT /api/v1/admin/security/cors")]
    public async Task RuntimeCors_PersistsOrigins_AndAppliesDynamicallyWithoutRestart()
    {
        using var host = CreateHost();
        using var adminClient = CreateAdminClient(host.Factory);

        // 1. Initial GET returns startup configuration source.
        using var getInitial = await adminClient.GetAsync("/api/v1/admin/security/cors");
        getInitial.Be200Ok();
        using var initialDoc = JsonDocument.Parse(await getInitial.Content.ReadAsStringAsync());
        initialDoc.RootElement.GetProperty("data").GetProperty("source").GetString().Should().Be("configuration");

        // 2. Rejects wildcard origin with allowCredentials=true.
        using var invalidWildcard = await PutJsonAsync(adminClient, "/api/v1/admin/security/cors", """
        { "allowedOrigins": ["*"], "allowCredentials": true }
        """);
        invalidWildcard.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 3. Persist new allowed origin and verify live CORS header without restarting the host!
        using var putCors = await PutJsonAsync(adminClient, "/api/v1/admin/security/cors", """
        {
            "allowedOrigins": ["https://gis.maui.gov", "https://*.example.org"],
            "allowCredentials": false,
            "preflightMaxAgeMinutes": 15
        }
        """);
        putCors.Be200Ok();
        using var savedDoc = JsonDocument.Parse(await putCors.Content.ReadAsStringAsync());
        var savedData = savedDoc.RootElement.GetProperty("data");
        savedData.GetProperty("source").GetString().Should().Be("database");
        savedData.GetProperty("preflightMaxAgeMinutes").GetInt32().Should().Be(15);
        savedData.GetProperty("allowedOrigins").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(["https://gis.maui.gov", "https://*.example.org"]);

        using var corsClient = host.Factory.CreateClient();
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/v1/admin/auth/config");
        preflight.Headers.Add("Origin", "https://gis.maui.gov");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        using var preflightResp = await corsClient.SendAsync(preflight);
        preflightResp.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowedHeaders).Should().BeTrue();
        allowedHeaders.Should().Contain("https://gis.maui.gov");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections/discover-databases")]
    public async Task DiscoverDatabases_ReturnsDatabaseNames_AndRejectsUnsupportedProviders()
    {
        var stubDiscovery = new StubDatabaseDiscoveryService(["honua_gis", "maui_parcels", "postgres"]);
        using var host = CreateHost(discoveryService: stubDiscovery);
        using var adminClient = CreateAdminClient(host.Factory);

        using var response = await PostJsonAsync(adminClient, "/api/v1/admin/connections/discover-databases", """
        {
            "provider": "postgis",
            "host": "db.internal.local",
            "port": 5432,
            "username": "gis_reader",
            "password": "secret",
            "sslRequired": false,
            "sslMode": "Prefer"
        }
        """);
        response.Be200Ok();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        data.GetProperty("provider").GetString().Should().Be("postgis");
        data.GetProperty("databases").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(["honua_gis", "maui_parcels", "postgres"]);

        using var unsupportedResp = await PostJsonAsync(adminClient, "/api/v1/admin/connections/discover-databases", """
        {
            "provider": "oracle",
            "host": "oracle.internal.local",
            "username": "scott"
        }
        """);
        unsupportedResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/connections/{connectionId}")]
    public async Task UpdateConnection_UpdatesSecretReferenceAndSecretType()
    {
        var connectionId = Guid.NewGuid();
        var registry = new InMemorySingleConnectionRegistry(new DataConnection
        {
            ConnectionId = connectionId,
            Name = "maui-postgis",
            Description = "Old description",
            Provider = "postgis",
            Host = "old-db.internal",
            Port = 5432,
            DatabaseName = "gis_old",
            Username = "gis_user",
            SslRequired = true,
            SslMode = SslMode.Require,
            ConnectionStringEncrypted = Encoding.UTF8.GetBytes("Host=old-db.internal"),
            EncryptionKeyVersion = 1,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            CreatedBy = "admin",
        });

        using var host = CreateHost(connectionRegistry: registry);
        using var adminClient = CreateAdminClient(host.Factory);

        using var updateResp = await PutJsonAsync(adminClient, $"/api/v1/admin/connections/{connectionId}", """
        {
            "description": "Updated Maui GIS",
            "host": "prod-db.internal",
            "port": 5433,
            "databaseName": "maui_prod",
            "secretType": "aws-secrets-manager",
            "secretReference": "arn:aws:secretsmanager:us-west-2:123456789012:secret:honua/maui"
        }
        """);
        updateResp.Be200Ok();
        registry.Stored.Description.Should().Be("Updated Maui GIS");
        registry.Stored.Host.Should().Be("prod-db.internal");
        registry.Stored.Port.Should().Be(5433);
        registry.Stored.DatabaseName.Should().Be("maui_prod");
        registry.Stored.SecretType.Should().Be("aws-secrets-manager");
        registry.Stored.SecretRef.Should().Be("arn:aws:secretsmanager:us-west-2:123456789012:secret:honua/maui");
        registry.Stored.ConnectionStringEncrypted.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/settings/runtime")]
    [Endpoint("PUT /api/v1/admin/settings/runtime")]
    public async Task RuntimeServerSettings_RoundTripsAndClearsOptionalValues()
    {
        using var host = CreateHost();
        using var adminClient = CreateAdminClient(host.Factory);

        using var getInitial = await adminClient.GetAsync("/api/v1/admin/settings/runtime");
        getInitial.Be200Ok();
        using var initialDoc = JsonDocument.Parse(await getInitial.Content.ReadAsStringAsync());
        initialDoc.RootElement.GetProperty("data").GetProperty("source").GetString().Should().Be("configuration");

        using var putResp = await PutJsonAsync(adminClient, "/api/v1/admin/settings/runtime", """
        {
            "publicCatalogEnabled": false,
            "defaultMaxRecordCount": 5000,
            "defaultBasemapUrl": "https://demotiles.maplibre.org/style.json",
            "mapboxToken": "pk.test_token_value"
        }
        """);
        putResp.Be200Ok();
        using var savedDoc = JsonDocument.Parse(await putResp.Content.ReadAsStringAsync());
        var saved = savedDoc.RootElement.GetProperty("data");
        saved.GetProperty("source").GetString().Should().Be("database");
        saved.GetProperty("publicCatalogEnabled").GetBoolean().Should().BeFalse();
        saved.GetProperty("defaultMaxRecordCount").GetInt32().Should().Be(5000);
        saved.GetProperty("defaultBasemapUrl").GetString().Should().Be("https://demotiles.maplibre.org/style.json");
        saved.GetProperty("mapboxToken").GetString().Should().Be("pk.test_token_value");
        saved.GetProperty("hasMapboxToken").GetBoolean().Should().BeTrue();

        // Clear token & basemap URL.
        using var clearResp = await PutJsonAsync(adminClient, "/api/v1/admin/settings/runtime", """
        {
            "defaultBasemapUrl": "",
            "clearMapboxToken": true
        }
        """);
        clearResp.Be200Ok();
        using var clearedDoc = JsonDocument.Parse(await clearResp.Content.ReadAsStringAsync());
        var cleared = clearedDoc.RootElement.GetProperty("data");
        cleared.GetProperty("hasMapboxToken").GetBoolean().Should().BeFalse();
        cleared.TryGetProperty("defaultBasemapUrl", out _).Should().BeFalse();
        cleared.GetProperty("defaultMaxRecordCount").GetInt32().Should().Be(5000);

        // Invalid record count returns 400.
        using var invalidResp = await PutJsonAsync(adminClient, "/api/v1/admin/settings/runtime", """
        { "defaultMaxRecordCount": 0 }
        """);
        invalidResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void GovernedChangeRoutes_InProcessInventory_MatchesCommittedFiles()
    {
        using var host = CreateHost();
        var endpoints = host.Factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(AgentChangeRoutes.IsGoverned)
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods ? methods : ["ANY"])
                .Where(method => method == "ANY" || AgentChangeRoutes.IsChange(method))
                .Select(method => (Method: method.ToUpperInvariant(), Pattern: endpoint.RoutePattern.RawText!, Endpoint: endpoint)))
            .DistinctBy(route => (route.Method, route.Pattern))
            .ToArray();

        var repoRoot = FindRepositoryRoot();
        var inventoryPath = Path.Join(repoRoot, "tests", "dotnet", "Honua.Server.Tests", "Features", "Security", "agent-change-routes.txt");
        var rulesPath = Path.Join(repoRoot, "tests", "dotnet", "Honua.Server.Tests", "Features", "Security", "agent-route-rules.txt");

        var actualInventory = endpoints
            .Select(r => $"{r.Method} {r.Pattern}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        var committedInventory = ReadList(inventoryPath);
        committedInventory.Should().BeInAscendingOrder(StringComparer.Ordinal).And.OnlyHaveUniqueItems();
        actualInventory.Should().BeSubsetOf(committedInventory,
            "every governed change route mapped by the host must be listed in agent-change-routes.txt");

        string[] wave2Routes =
        [
            "POST /api/v{version:apiVersion}/admin/connections/discover-databases",
            "POST /api/v{version:apiVersion}/admin/users/",
            "PUT /api/v{version:apiVersion}/admin/security/cors",
            "PUT /api/v{version:apiVersion}/admin/settings/runtime",
            "PUT /api/v{version:apiVersion}/admin/users/{id}/password",
        ];
        actualInventory.Should().Contain(wave2Routes);
        committedInventory.Should().Contain(wave2Routes);

        var actualRules = endpoints
            .Where(r => AgentChangeRoutes.HasRouteAgentRule(r.Endpoint))
            .Select(r => $"{r.Method} {r.Pattern} | {r.Endpoint.Metadata.GetMetadata<RouteAgentRuleMetadata>()!.Reason}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        var committedRules = ReadList(rulesPath);
        committedRules.Should().BeInAscendingOrder(StringComparer.Ordinal).And.OnlyHaveUniqueItems();
        actualRules.Should().BeSubsetOf(committedRules,
            "every governed change route with its own agent rule must match agent-route-rules.txt");
        actualRules.Should().Contain(
            "POST /api/v{version:apiVersion}/admin/connections/discover-databases | Discovers database names and changes nothing; the attempt is audited.");
    }

    private static HttpClient CreateAdminClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword);
        return client;
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string path, string payload)
    {
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await client.PostAsync(path, content);
    }

    private static async Task<HttpResponseMessage> PutJsonAsync(HttpClient client, string path, string payload)
    {
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await client.PutAsync(path, content);
    }

    private static Wave2TestHost CreateHost(
        IPostgresDatabaseDiscoveryService? discoveryService = null,
        ISecureConnectionRegistry? connectionRegistry = null)
        => new(discoveryService, connectionRegistry);

    private sealed class Wave2TestHost : IDisposable
    {
        private readonly TestWebApplicationFactory _root = new();

        public Wave2TestHost(
            IPostgresDatabaseDiscoveryService? discoveryService,
            ISecureConnectionRegistry? connectionRegistry)
        {
            Factory = _root.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["HONUA_DEV_AUTH"] = "false",
                        ["HONUA_ADMIN_PASSWORD"] = AdminPassword,
                        ["Cors:AllowedOrigins:0"] = "https://console.example.com",
                        ["Authentication:OperatorBearer:Enabled"] = "true",
                        ["Authentication:OperatorBearer:SigningKey"] = "wave2-test-operator-bearer-signing-key-minimum-32-chars",
                        ["Authentication:OperatorBearer:MaxLifetimeMinutes"] = "5",
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.TryAddSingleton<IConnectionHostAllowlist>(
                        new ConnectionHostAllowlist(new ConnectionHostAllowlistOptions()));

                    if (discoveryService is not null)
                    {
                        services.RemoveAll<IPostgresDatabaseDiscoveryService>();
                        services.AddSingleton(discoveryService);
                    }

                    if (connectionRegistry is not null)
                    {
                        services.RemoveAll<ISecureConnectionRegistry>();
                        services.AddSingleton(connectionRegistry);
                    }
                });
            });
        }

        public WebApplicationFactory<Program> Factory { get; }

        public void Dispose()
        {
            Factory.Dispose();
            _root.Dispose();
        }
    }

    private static string[] ReadList(string path)
        => File.ReadAllLines(path)
            .Where(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith('#'))
            .Select(line => line.Trim())
            .ToArray();

    private static string FindRepositoryRoot([CallerFilePath] string sourceFilePath = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(sourceFilePath), AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            var directory = new DirectoryInfo(start);
            while (directory is not null && !File.Exists(Path.Join(directory.FullName, "Honua.sln")))
            {
                directory = directory.Parent;
            }

            if (directory is not null)
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Repository root containing Honua.sln could not be located.");
    }

    private sealed class StubDatabaseDiscoveryService(IReadOnlyList<string> databases) : IPostgresDatabaseDiscoveryService
    {
        public Task<IReadOnlyList<string>> ListDatabasesAsync(
            string connectionString,
            CancellationToken cancellationToken = default)
            => Task.FromResult(databases);
    }

    private sealed class InMemorySingleConnectionRegistry(DataConnection initial) : ISecureConnectionRegistry
    {
        public DataConnection Stored { get; private set; } = initial;

        public Task<DataConnection> CreateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default)
        {
            Stored = connection;
            return Task.FromResult(connection);
        }

        public Task RegisterConnectionAsync(DataConnection connection)
        {
            Stored = connection;
            return Task.CompletedTask;
        }

        public Task<DataConnection?> GetConnectionAsync(string connectionId)
            => Task.FromResult<DataConnection?>(Guid.TryParse(connectionId, out var id) && id == Stored.ConnectionId ? Stored : null);

        public Task<DataConnection?> GetConnectionAsync(string connectionId, CancellationToken cancellationToken)
            => GetConnectionAsync(connectionId);

        public Task<DataConnection?> GetConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult<DataConnection?>(connectionId == Stored.ConnectionId ? Stored : null);

        public Task<DataConnection?> GetConnectionByNameAsync(string name, CancellationToken cancellationToken = default)
            => Task.FromResult<DataConnection?>(string.Equals(name, Stored.Name, StringComparison.OrdinalIgnoreCase) ? Stored : null);

        public Task<IEnumerable<DataConnection>> GetAllConnectionsAsync()
            => Task.FromResult<IEnumerable<DataConnection>>([Stored]);

        public Task<IEnumerable<DataConnection>> GetActiveConnectionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<DataConnection>>([Stored]);

        public Task<DataConnection> UpdateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default)
        {
            Stored = connection;
            return Task.FromResult(connection);
        }

        public Task<bool> RemoveConnectionAsync(string connectionId) => Task.FromResult(false);

        public Task<bool> DeleteConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<Dictionary<string, ConnectionHealthStatus>> TestAllConnectionsAsync()
            => Task.FromResult(new Dictionary<string, ConnectionHealthStatus>());

        public Task UpdateHealthStatusAsync(string connectionId, bool isHealthy, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}

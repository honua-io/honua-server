// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public partial class SecureConnectionEndpointsTests : IClassFixture<SecureConnectionEndpointsTests.DefaultApplicationHost>, IAsyncLifetime
{
    private const string AdminPassword = "secure-connection-admin-key";
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
    private readonly DefaultApplicationHost _defaultApplication;
    private readonly PortContractHost _portContractHost;
    private WebAppFixture _fixture = null!;
    private HttpClient _client = null!;
    private ISecureConnectionRegistry _registry = null!;

    public SecureConnectionEndpointsTests(DefaultApplicationHost defaultApplication, PortContractHost portContractHost)
    {
        _defaultApplication = defaultApplication;
        _portContractHost = portContractHost;
    }

    private static WebAppFixture CreateFixture() => new WebAppFixture()
        .UseSeed("tests/seed/server.yaml")
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        });

    public Task InitializeAsync() => Task.CompletedTask;

    private async Task InitializeDefaultApplicationAsync()
    {
        _fixture = await _defaultApplication.GetApplicationAsync();
        _client = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        using var scope = _fixture.Services.CreateScope();
        _registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        return Task.CompletedTask;
    }

    public sealed class DefaultApplicationHost : IAsyncLifetime
    {
        private readonly WebAppFixture _application = CreateFixture();
        private readonly Lazy<Task> _startup;

        public DefaultApplicationHost()
        {
            _startup = new Lazy<Task>(_application.InitializeAsync);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task<WebAppFixture> GetApplicationAsync()
        {
            await _startup.Value;
            return _application;
        }

        public Task DisposeAsync() => _application.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections")]
    public async Task GetConnections_WithAdminAuth_ReturnsConnections()
    {
        await InitializeDefaultApplicationAsync();

        // Act
        var response = await _client.GetAsync("/api/v1/admin/connections");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var jsonResponse = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize<ApiResponse<SecureConnectionSummary[]>>(jsonResponse, _jsonOptions);

        Assert.NotNull(apiResponse);
        Assert.True(apiResponse.Success);
        Assert.NotNull(apiResponse.Data);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections")]
    public async Task GetConnections_WithoutAdminAuth_ReturnsUnauthorized()
    {
        await InitializeDefaultApplicationAsync();

        // Arrange
        using var unauthorizedClient = _fixture.CreateClient(); // No admin auth

        // Act
        var response = await unauthorizedClient.GetAsync("/api/v1/admin/connections");

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_ValidEncryptedConnection_ReturnsCreated()
    {
        await InitializeDefaultApplicationAsync();

        // Arrange
        var request = new CreateSecureConnectionRequest
        {
            Name = $"test-encrypted-{Guid.NewGuid():N}",
            Description = "Test encrypted connection",
            Host = "localhost",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "testuser",
            Provider = "PostgreSQL",
            Password = "testpassword123",
            SslRequired = true,
            SslMode = "Require"
        };

        var jsonContent = JsonSerializer.Serialize(request, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/connections", content);

        // Assert
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize<ApiResponse<SecureConnectionSummary>>(responseJson, _jsonOptions);

        Assert.NotNull(apiResponse);
        Assert.True(apiResponse.Success);
        Assert.NotNull(apiResponse.Data);
        Assert.Equal(request.Name, apiResponse.Data.Name);
        Assert.Equal(request.Host, apiResponse.Data.Host);
        Assert.Equal("postgresql", apiResponse.Data.Provider);
        Assert.Equal("managed", apiResponse.Data.StorageType);

        // Verify location header
        Assert.NotNull(response.Headers.Location);
        Assert.Contains(apiResponse.Data.ConnectionId.ToString(), response.Headers.Location.ToString());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_ValidSecretRefConnection_ReturnsCreated()
    {
        await InitializeDefaultApplicationAsync();
        using var _ = UseResolvableTestSecret();

        // Arrange
        var request = new CreateSecureConnectionRequest
        {
            Name = $"test-secretref-{Guid.NewGuid():N}",
            Description = "Test secret reference connection",
            Host = "localhost",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "testuser",
            SecretReference = "env:HONUA_TEST_DB_CONNECTION",
            SecretType = "environment",
            SslRequired = true,
            SslMode = "Require"
        };

        // A value that is not a whole reference, or a reference the operator policy does not
        // permit, is rejected before anything is stored or probed.
        var refusedPayloads = new[]
        {
            "env:UNLISTED_DB_CONNECTION",
            "Host=localhost;Database=testdb;Username=testuser;Password={env:HONUA_TEST_DB_CONNECTION}",
            "Host=localhost;Database=testdb;Username=testuser;Password=inline"
        }.Select(refusedReference => JsonSerializer.Serialize(
            new CreateSecureConnectionRequest
            {
                Name = $"test-secretref-refused-{Guid.NewGuid():N}",
                Host = "localhost",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "testuser",
                SecretReference = refusedReference,
                SecretType = "environment",
                SslRequired = true,
                SslMode = "Require"
            },
            _jsonOptions));

        foreach (var refusedJson in refusedPayloads)
        {

            using var refusedCreate = new StringContent(refusedJson, Encoding.UTF8, "application/json");
            var refusedCreateResponse = await _client.PostAsync("/api/v1/admin/connections", refusedCreate);
            Assert.Equal(HttpStatusCode.BadRequest, refusedCreateResponse.StatusCode);

            using var refusedTest = new StringContent(refusedJson, Encoding.UTF8, "application/json");
            var refusedTestResponse = await _client.PostAsync("/api/v1/admin/connections/test", refusedTest);
            Assert.Equal(HttpStatusCode.BadRequest, refusedTestResponse.StatusCode);
        }

        var jsonContent = JsonSerializer.Serialize(request, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/connections", content);

        // Assert
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize<ApiResponse<SecureConnectionSummary>>(responseJson, _jsonOptions);

        Assert.NotNull(apiResponse);
        Assert.True(apiResponse.Success);
        Assert.NotNull(apiResponse.Data);
        Assert.Equal("external", apiResponse.Data.StorageType);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_InvalidRequest_ReturnsBadRequest()
    {
        await InitializeDefaultApplicationAsync();

        // Arrange - Request with both password and secret reference (invalid)
        var request = new CreateSecureConnectionRequest
        {
            Name = "invalid-connection",
            Host = "localhost",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "testuser",
            Password = "password123",
            SecretReference = "env:SECRET",
            SecretType = "environment",
            SslRequired = true,
            SslMode = "Require"
        };

        var jsonContent = JsonSerializer.Serialize(request, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/connections", content);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Endpoint("POST /api/v1/admin/connections")]
    [InlineData("Allow")]
    [InlineData("Prefer")]
    public async Task CreateConnection_SslRequiredRejectsFallbackSslModes(string sslMode)
    {
        await InitializeDefaultApplicationAsync();

        var request = new CreateSecureConnectionRequest
        {
            Name = $"test-invalid-ssl-{Guid.NewGuid():N}",
            Host = "localhost",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "testuser",
            Password = "testpassword123",
            SslRequired = true,
            SslMode = sslMode
        };

        var jsonContent = JsonSerializer.Serialize(request, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/v1/admin/connections", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        Assert.Contains("SSL mode must require encrypted transport when SSL is required", responseJson, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}")]
    public async Task GetConnection_ExistingConnection_ReturnsDetail()
    {
        await InitializeDefaultApplicationAsync();

        // Arrange - Create a test connection first
        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: $"test-get-detail-{Guid.NewGuid():N}",
            host: "localhost",
            port: 5432,
            databaseName: "testdb",
            username: "testuser",
            encryptedConnectionString: new byte[] { 1, 2, 3, 4, 5 },
            encryptionKeyVersion: 1,
            createdBy: "test-user");

        var created = await _registry.CreateConnectionAsync(connection);

        // Act
        var response = await _client.GetAsync($"/api/v1/admin/connections/{created.ConnectionId}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize<ApiResponse<SecureConnectionDetail>>(responseJson, _jsonOptions);

        Assert.NotNull(apiResponse);
        Assert.True(apiResponse.Success);
        Assert.NotNull(apiResponse.Data);
        Assert.Equal(created.ConnectionId, apiResponse.Data.ConnectionId);
        Assert.Equal(created.Name, apiResponse.Data.Name);

        // Verify sensitive data is not exposed
        Assert.DoesNotContain("password", responseJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", responseJson, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}")]
    public async Task GetConnection_NonExistentConnection_ReturnsNotFound()
    {
        await InitializeDefaultApplicationAsync();

        // Arrange
        var nonExistentId = Guid.NewGuid();

        // Act
        var response = await _client.GetAsync($"/api/v1/admin/connections/{nonExistentId}");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections/{id}/test")]
    public async Task TestConnection_ValidConnection_ReturnsTestResult()
    {
        await InitializeDefaultApplicationAsync();

        // Arrange - Create a test connection
        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: $"test-health-{Guid.NewGuid():N}",
            host: "localhost",
            port: 5432,
            databaseName: "testdb",
            username: "testuser",
            encryptedConnectionString: new byte[] { 1, 2, 3, 4, 5 },
            encryptionKeyVersion: 1,
            createdBy: "test-user");

        var created = await _registry.CreateConnectionAsync(connection);

        // Act
        var response = await _client.PostAsync($"/api/v1/admin/connections/{created.ConnectionId}/test", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize<ApiResponse<ConnectionTestResult>>(responseJson, _jsonOptions);

        Assert.NotNull(apiResponse);
        Assert.True(apiResponse.Success);
        Assert.NotNull(apiResponse.Data);
        Assert.Equal(created.ConnectionId, apiResponse.Data.ConnectionId);
        Assert.Equal(created.Name, apiResponse.Data.ConnectionName);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections/test")]
    public async Task TestDraftConnection_WithValidRequest_ReturnsResultOrBadRequest()
    {
        var driver = new FailingConnectionDriver(ConnectionFailureReason.ConnectionRefused);
        var localFixture = CreateFixtureWithDriver(driver);
        try
        {
            await localFixture.InitializeAsync();
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            var request = new CreateSecureConnectionRequest
            {
                Name = $"draft-test-{Guid.NewGuid():N}",
                Host = "localhost",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "testuser",
                Password = "testpassword123",
                SslRequired = true,
                SslMode = "Require"
            };
            using var content = new StringContent(JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json");
            var response = await client.PostAsync("/api/v1/admin/connections/test", content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var payload = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(payload);
            document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(payload);
            var data = document.RootElement.GetProperty("data");
            data.GetProperty("connectionName").GetString().Should().Be(request.Name);
            data.GetProperty("isHealthy").GetBoolean().Should().BeFalse(payload);
            data.GetProperty("failureCode").GetString().Should().Be("connection-refused");
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections/test")]
    public async Task TestDraftConnection_UsesRequestedSslMode_WhenBuildingConnectionString()
    {
        // Arrange. The draft-connection-test path is provider-aware: it resolves an
        // IConnectionDriver for the request's provider (default "postgis") and builds
        // the connection string through that driver, only falling back to the
        // IDatabaseConnectionStringBuilder when no driver is registered. Capture the
        // SslMode through the live driver seam so the test follows the actual code path.
        var capturingDriver = new CapturingConnectionDriver();
        var localFixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IConnectionDriverRegistry>();
                services.AddSingleton<IConnectionDriverRegistry>(
                    new ConnectionDriverRegistry([capturingDriver]));

                services.RemoveAll<IConnectionHealthTester>();
                services.AddSingleton<IConnectionHealthTester>(new AlwaysHealthyConnectionTester());
            });

        try
        {
            await localFixture.InitializeAsync();
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            var request = new CreateSecureConnectionRequest
            {
                Name = $"draft-sslmode-{Guid.NewGuid():N}",
                Host = "localhost",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "testuser",
                Password = "testpassword123",
                SslRequired = true,
                SslMode = "VerifyFull"
            };

            var jsonContent = JsonSerializer.Serialize(request, _jsonOptions);
            using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

            // Act
            var response = await client.PostAsync("/api/v1/admin/connections/test", content);

            // Assert
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            capturingDriver.LastSslMode.Should().Be(SslMode.VerifyFull);
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData(false, false, null, 5432, true, false)]
    [InlineData(false, false, 6432, 6432, true, false)]
    [InlineData(false, true, null, 0, true, false)]
    [InlineData(false, true, 6432, 6432, true, false)]
    [InlineData(true, false, null, 5432, true, false)]
    [InlineData(true, false, 6432, 6432, true, false)]
    [InlineData(true, true, null, 0, true, false)]
    [InlineData(true, true, 6432, 6432, true, false)]
    [InlineData(true, true, 5432, 5432, false, false)]
    [InlineData(false, false, 0, 0, false, false)]
    [InlineData(false, false, -1, -1, false, false)]
    [InlineData(false, false, 65536, 65536, false, false)]
    [InlineData(false, true, 0, 0, false, false)]
    [InlineData(false, true, -1, -1, false, false)]
    [InlineData(false, true, 65536, 65536, false, false)]
    [InlineData(true, false, 0, 0, false, false)]
    [InlineData(true, false, -1, -1, false, false)]
    [InlineData(true, false, 65536, 65536, false, false)]
    [InlineData(true, true, 0, 0, false, false)]
    [InlineData(true, true, -1, -1, false, false)]
    [InlineData(true, true, 65536, 65536, false, false)]
    [InlineData(false, false, null, 5432, true, true)]
    [InlineData(false, true, null, 0, true, true)]
    [InlineData(true, false, null, 5432, true, true)]
    [InlineData(true, true, null, 0, true, true)]
    [Endpoint("POST /api/v1/admin/connections")]
    [Endpoint("POST /api/v1/admin/connections/test")]
    public async Task ConnectionPort_OmittedDefaultsAndExplicitAssertions_AreEnforced(
        bool draft, bool external, int? declaredPort, int storedPort, bool accepted, bool explicitNull)
    {
        var localFixture = await _portContractHost.BorrowAsync();
        var driver = _portContractHost.Driver;
        using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        localFixture.Services.GetRequiredService<IConnectionDriverRegistry>()
            .Find(DataProviderNames.Postgis).Should().BeSameAs(driver);
        var name = $"port-contract-{Guid.NewGuid():N}";
        var request = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["host"] = "localhost",
            ["databaseName"] = "test",
            ["username"] = "test",
            ["sslRequired"] = true,
            ["sslMode"] = "Require"
        };
        if (declaredPort.HasValue || explicitNull)
        {
            request["port"] = declaredPort;
        }
        if (external)
        {
            request["secretReference"] = "env:TEST_CONNECTION";
            request["secretType"] = "environment";
        }
        else
        {
            request["password"] = "test";
        }
        using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(
            draft ? "/api/v1/admin/connections/test" : "/api/v1/admin/connections", content);
        response.StatusCode.Should().Be(accepted
            ? (draft ? HttpStatusCode.OK : HttpStatusCode.Created)
            : HttpStatusCode.BadRequest);
        driver.ProbeCount.Should().Be(draft && accepted ? 1 : 0);
        if (draft && accepted)
        {
            driver.LastProbedPort.Should().Be(external ? 6432 : storedPort);
            var result = JsonSerializer.Deserialize<ApiResponse<ConnectionTestResult>>(
                await response.Content.ReadAsStringAsync(), _jsonOptions);
            result!.Data!.IsHealthy.Should().BeTrue();
        }
        using var scope = localFixture.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        var connections = await registry.GetAllConnectionsAsync();
        if (!draft && accepted)
        {
            var stored = connections.Single(c => c.Name == name);
            stored.Port.Should().Be(storedPort);
            stored.IsEncrypted.Should().Be(!external);
            stored.Validate().Should().BeTrue();
            var byId = await registry.GetConnectionAsync(stored.ConnectionId);
            byId.Should().NotBeNull();
            byId!.Port.Should().Be(storedPort);
            byId.IsEncrypted.Should().Be(!external);
            byId.Validate().Should().BeTrue();
            if (!external)
            {
                driver.LastPort.Should().Be(storedPort);
            }
        }
        else
        {
            connections.Should().NotContain(c => c.Name == name);
        }
        if (draft && accepted && !external)
        {
            driver.LastPort.Should().Be(storedPort);
        }
    }

    [IntegrationTheory]
    [InlineData("Host=localhost;Port=5432;Database=test;Username=test;Password=sensitive-value;SSL Mode=Require;Options=-c statement_timeout=0")]
    [InlineData("Host=denied.example.com;Port=5432;Database=test;Username=test;Password=sensitive-value;SSL Mode=Require")]
    [Endpoint("POST /api/v1/admin/connections/test")]
    public async Task TestDraftConnection_ForbiddenResolvedSecret_ReturnsRedactedDenialWithoutProbing(string resolvedString)
    {
        var driver = new CapturingConnectionDriver();
        var secrets = Substitute.For<IRequestSecretReferenceResolver>();
        secrets.Evaluate(Arg.Any<string>()).Returns(RequestSecretReferenceDecision.Permitted());
        secrets.ResolveDataConnectionSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(resolvedString);
        var localFixture = CreateAllowlistFixture(["localhost"], false, out var audit)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRequestSecretReferenceResolver>();
                services.AddSingleton(secrets);
                services.RemoveAll<IConnectionDriverRegistry>();
                services.AddSingleton<IConnectionDriverRegistry>(new ConnectionDriverRegistry([driver]));
            });
        await localFixture.InitializeAsync();
        try
        {
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            var request = new CreateSecureConnectionRequest
            {
                Name = "forbidden-draft",
                Host = "localhost",
                Port = 5432,
                DatabaseName = "test",
                Username = "test",
                SecretReference = "env:TEST_CONNECTION",
                SecretType = "environment",
                SslRequired = true,
                SslMode = "Require"
            };
            using var content = new StringContent(JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json");
            var response = await client.PostAsync("/api/v1/admin/connections/test", content);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain("connection security policy").And.NotContain("sensitive-value").And.NotContain("statement_timeout");
            driver.ProbeCount.Should().Be(0);
            var denial = await WaitForEventAsync(audit, e => e.Action == "connection.test" && e.Outcome == AuditOutcome.Denied);
            denial.Should().NotBeNull();
            JsonSerializer.Serialize(denial).Should().NotContain("sensitive-value").And.NotContain("statement_timeout");
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Endpoint("POST /api/v1/admin/connections/test")]
    [InlineData("Allow")]
    [InlineData("Prefer")]
    public async Task TestDraftConnection_SslRequiredRejectsFallbackSslModes(string sslMode)
    {
        await InitializeDefaultApplicationAsync();

        var request = new CreateSecureConnectionRequest
        {
            Name = $"draft-invalid-ssl-{Guid.NewGuid():N}",
            Host = "localhost",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "testuser",
            Password = "testpassword123",
            SslRequired = true,
            SslMode = sslMode
        };

        var jsonContent = JsonSerializer.Serialize(request, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/v1/admin/connections/test", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        Assert.Contains("SSL mode must require encrypted transport when SSL is required", responseJson, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections/encryption/validate")]
    public async Task ValidateEncryption_WithAdminAuth_ReturnsValidationResult()
    {
        await InitializeDefaultApplicationAsync();

        // Act
        var response = await _client.PostAsync("/api/v1/admin/connections/encryption/validate", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize<ApiResponse<EncryptionValidationResult>>(responseJson, _jsonOptions);

        Assert.NotNull(apiResponse);
        Assert.True(apiResponse.Success);
        Assert.NotNull(apiResponse.Data);
        Assert.True(apiResponse.Data.IsValid); // Should be valid in test environment
        Assert.True(apiResponse.Data.CurrentKeyVersion > 0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_DuplicateName_ReturnsBadRequest()
    {
        await InitializeDefaultApplicationAsync();

        // Arrange - Create first connection
        var firstRequest = new CreateSecureConnectionRequest
        {
            Name = $"test-duplicate-{Guid.NewGuid():N}",
            Host = "localhost",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "testuser",
            Password = "testpassword123",
            SslRequired = true,
            SslMode = "Require"
        };

        var jsonContent = JsonSerializer.Serialize(firstRequest, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        var firstResponse = await _client.PostAsync("/api/v1/admin/connections", content);
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);

        // Act - Try to create second connection with same name
        var secondResponse = await _client.PostAsync("/api/v1/admin/connections", content);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, secondResponse.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_WhenEncryptionServiceThrowsInvalidOperation_ReturnsInternalServerError()
    {
        const string sensitiveError = "encryption failed secret=abc123";

        var localFixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IConnectionEncryptionService>();
                services.AddSingleton<IConnectionEncryptionService>(
                    new ThrowingEncryptionService(
                        new InvalidOperationException(sensitiveError),
                        failureTrigger: "testpassword123"));
            });

        await localFixture.InitializeAsync();

        try
        {
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            var request = new CreateSecureConnectionRequest
            {
                Name = $"test-encryption-failure-{Guid.NewGuid():N}",
                Host = "localhost",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "testuser",
                Password = "testpassword123",
                SslRequired = true,
                SslMode = "Require"
            };

            var jsonContent = JsonSerializer.Serialize(request, _jsonOptions);
            using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

            var response = await client.PostAsync("/api/v1/admin/connections", content);

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var responseBody = await response.Content.ReadAsStringAsync();
            responseBody.Should().NotContain(sensitiveError);
            responseBody.Should().NotContain("secret=abc123");
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    [Endpoint("GET /api/v1/admin/connections")]
    public async Task Endpoints_ResponsesSanitized_NoSensitiveDataExposed()
    {
        await InitializeDefaultApplicationAsync();

        // This test ensures that API responses never contain sensitive information
        // like passwords, encryption keys, or actual secret values

        // Arrange - Create connection with password
        var request = new CreateSecureConnectionRequest
        {
            Name = $"test-sanitized-{Guid.NewGuid():N}",
            Host = "localhost",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "testuser",
            Password = "super-secret-password-123!@#",
            SslRequired = true,
            SslMode = "Require"
        };

        var jsonContent = JsonSerializer.Serialize(request, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var createResponse = await _client.PostAsync("/api/v1/admin/connections", content);
        var createResponseJson = await createResponse.Content.ReadAsStringAsync();

        var listResponse = await _client.GetAsync("/api/v1/admin/connections");
        var listResponseJson = await listResponse.Content.ReadAsStringAsync();

        // Assert - No sensitive data should appear in any response
        var sensitiveTerms = new[] { "super-secret-password", "password", "secret", "encrypted", "key" };

        foreach (var term in sensitiveTerms)
        {
            Assert.DoesNotContain(term, createResponseJson, StringComparison.OrdinalIgnoreCase);
        }

        // The password should not appear in the list response
        Assert.DoesNotContain("super-secret-password", listResponseJson, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    public async Task UpdateConnection_ExistingConnection_ReturnsUpdatedSummary()
    {
        await InitializeDefaultApplicationAsync();

        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: $"test-update-{Guid.NewGuid():N}",
            host: "localhost",
            port: 5432,
            databaseName: "testdb",
            username: "testuser",
            encryptedConnectionString: new byte[] { 1, 2, 3, 4, 5 },
            encryptionKeyVersion: 1,
            createdBy: "test-user");

        var created = await _registry.CreateConnectionAsync(connection);

        var updateRequest = new UpdateSecureConnectionRequest
        {
            Description = "Updated description",
            IsActive = false
        };

        var jsonContent = JsonSerializer.Serialize(updateRequest, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        var response = await _client.PutAsync($"/api/v1/admin/connections/{created.ConnectionId}", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize<ApiResponse<SecureConnectionSummary>>(responseJson, _jsonOptions);

        Assert.NotNull(apiResponse);
        Assert.True(apiResponse.Success);
        Assert.NotNull(apiResponse.Data);
        Assert.Equal("Updated description", apiResponse.Data.Description);
        Assert.False(apiResponse.Data.IsActive);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    [InlineData("Allow")]
    [InlineData("Prefer")]
    public async Task UpdateConnection_SslRequiredRejectsFallbackSslModes(string sslMode)
    {
        await InitializeDefaultApplicationAsync();

        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: $"test-update-invalid-ssl-{Guid.NewGuid():N}",
            host: "localhost",
            port: 5432,
            databaseName: "testdb",
            username: "testuser",
            encryptedConnectionString: [1, 2, 3, 4, 5],
            encryptionKeyVersion: 1,
            createdBy: "test-user");

        var created = await _registry.CreateConnectionAsync(connection);

        var updateRequest = new UpdateSecureConnectionRequest
        {
            SslMode = sslMode,
            SslRequired = true
        };

        var jsonContent = JsonSerializer.Serialize(updateRequest, _jsonOptions);
        using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        var response = await _client.PutAsync($"/api/v1/admin/connections/{created.ConnectionId}", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        Assert.Contains("SSL mode must require encrypted transport when SSL is required", responseJson, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task DeleteConnection_ExistingConnection_ReturnsOk()
    {
        await InitializeDefaultApplicationAsync();

        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: $"test-delete-{Guid.NewGuid():N}",
            host: "localhost",
            port: 5432,
            databaseName: "testdb",
            username: "testuser",
            encryptedConnectionString: new byte[] { 5, 4, 3, 2, 1 },
            encryptionKeyVersion: 1,
            createdBy: "test-user");

        var created = await _registry.CreateConnectionAsync(connection);

        var response = await _client.DeleteAsync($"/api/v1/admin/connections/{created.ConnectionId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var deleted = await _registry.GetConnectionAsync(created.ConnectionId);
        Assert.Null(deleted);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections/encryption/rotate-key")]
    public async Task RotateEncryptionKey_WithAdminAuth_ReturnsBadRequest_BecauseRotationNotSupported()
    {
        await InitializeDefaultApplicationAsync();

        var response = await _client.PostAsync("/api/v1/admin/connections/encryption/rotate-key", null);

        // Key rotation is not supported at runtime (requires re-deployment with new master key)
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var responseJson = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize<ApiResponse<object>>(responseJson, _jsonOptions);

        Assert.NotNull(apiResponse);
        Assert.False(apiResponse.Success);
    }

    // ---- Governance: host allowlist enforcement ----

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_HostNotInConfiguredAllowlist_ReturnsBadRequest()
    {
        // Arrange. Stand up a fixture whose connection policy only permits a single
        // destination host, then attempt to register a connection to a different host.
        var localFixture = CreateAllowlistFixture(
            allowedHosts: ["db.allowed.example.com"],
            blockPrivateAddresses: false,
            out var audit);

        await localFixture.InitializeAsync();
        try
        {
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            var request = new CreateSecureConnectionRequest
            {
                Name = $"blocked-host-{Guid.NewGuid():N}",
                Host = "db.denied.example.com",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "testuser",
                Password = "testpassword123",
                SslRequired = true,
                SslMode = "Require"
            };

            using var content = new StringContent(
                JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json");

            // Act
            var response = await client.PostAsync("/api/v1/admin/connections", content);

            // Assert: policy rejects the destination, and the denial is audited.
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var responseJson = await response.Content.ReadAsStringAsync();
            responseJson.Should().Contain("allowlist");

            var denied = await WaitForEventAsync(
                audit,
                e => e.Action == "connection.create" && e.Outcome == AuditOutcome.Denied);
            denied.Should().NotBeNull();
            denied!.ResourceType.Should().Be("connection");
            denied.EventType.Should().Be(AuditEventType.ConfigChange);
            denied.Details.Should().Contain("db.denied.example.com");
            // The denied connection must never have been persisted.
            denied.ResourceId.Should().BeNull();
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_HostInConfiguredAllowlist_ReturnsCreatedAndAudited()
    {
        // Arrange. localhost is on the allowlist, so registration is permitted and the
        // create action is recorded with a success outcome and the persisted resource id.
        var localFixture = CreateAllowlistFixture(
            allowedHosts: ["localhost"],
            blockPrivateAddresses: false,
            out var audit);

        await localFixture.InitializeAsync();
        try
        {
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            var request = new CreateSecureConnectionRequest
            {
                Name = $"allowed-host-{Guid.NewGuid():N}",
                Host = "localhost",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "testuser",
                Password = "testpassword123",
                SslRequired = true,
                SslMode = "Require"
            };

            using var content = new StringContent(
                JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json");

            // Act
            var response = await client.PostAsync("/api/v1/admin/connections", content);

            // Assert
            response.StatusCode.Should().Be(HttpStatusCode.Created);

            var success = await WaitForEventAsync(
                audit,
                e => e.Action == "connection.create" && e.Outcome == AuditOutcome.Success);
            success.Should().NotBeNull();
            success!.ResourceId.Should().NotBeNullOrWhiteSpace();
            success.Details.Should().Contain("localhost");
            // Sanity: the audit detail must never leak the inline password.
            success.Details.Should().NotContain("testpassword123");
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_PrivateAddressBlocked_WhenPolicyBlocksPrivate()
    {
        // Arrange. A private-address block (no host allowlist) rejects a loopback literal,
        // reusing the same reserved-range coverage as the outbound-HTTP SSRF guard.
        var localFixture = CreateAllowlistFixture(
            allowedHosts: [],
            blockPrivateAddresses: true,
            out var audit);

        await localFixture.InitializeAsync();
        try
        {
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            var request = new CreateSecureConnectionRequest
            {
                Name = $"private-host-{Guid.NewGuid():N}",
                Host = "127.0.0.1",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "testuser",
                Password = "testpassword123",
                SslRequired = true,
                SslMode = "Require"
            };

            using var content = new StringContent(
                JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json");

            // Act
            var response = await client.PostAsync("/api/v1/admin/connections", content);

            // Assert
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var responseJson = await response.Content.ReadAsStringAsync();
            responseJson.Should().Contain("reserved");

            var denied = await WaitForEventAsync(
                audit,
                e => e.Action == "connection.create" && e.Outcome == AuditOutcome.Denied);
            denied.Should().NotBeNull();
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    // ---- Governance: connection audit trail ----

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task ConnectionLifecycle_EmitsCreateAndDeleteAuditEvents()
    {
        // With no allowlist configured (governance not enforced), the audit trail must
        // still record create and delete actions for the secure-connection domain.
        var localFixture = CreateAllowlistFixture(
            allowedHosts: [],
            blockPrivateAddresses: false,
            out var audit);

        await localFixture.InitializeAsync();
        try
        {
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            var request = new CreateSecureConnectionRequest
            {
                Name = $"lifecycle-{Guid.NewGuid():N}",
                Host = "localhost",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "testuser",
                Password = "testpassword123",
                SslRequired = true,
                SslMode = "Require"
            };

            using var content = new StringContent(
                JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json");

            var createResponse = await client.PostAsync("/api/v1/admin/connections", content);
            createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

            var createJson = await createResponse.Content.ReadAsStringAsync();
            var created = JsonSerializer.Deserialize<ApiResponse<SecureConnectionSummary>>(createJson, _jsonOptions);
            created!.Data.Should().NotBeNull();
            var connectionId = created.Data!.ConnectionId;

            var createEvent = await WaitForEventAsync(
                audit,
                e => e.Action == "connection.create" && e.Outcome == AuditOutcome.Success &&
                     e.ResourceId == connectionId.ToString());
            createEvent.Should().NotBeNull();

            // Act: delete the connection.
            var deleteResponse = await client.DeleteAsync($"/api/v1/admin/connections/{connectionId}");
            deleteResponse.StatusCode.Should().Be(HttpStatusCode.OK);

            // Assert: a delete audit event for the same resource is recorded.
            var deleteEvent = await WaitForEventAsync(
                audit,
                e => e.Action == "connection.delete" && e.Outcome == AuditOutcome.Success &&
                     e.ResourceId == connectionId.ToString());
            deleteEvent.Should().NotBeNull();
            deleteEvent!.EventType.Should().Be(AuditEventType.ConfigChange);
            deleteEvent.ResourceType.Should().Be("connection");
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateAllowlistFixture(
        string[] allowedHosts,
        bool blockPrivateAddresses,
        out CapturingAuditLog audit)
    {
        var capturingAudit = new CapturingAuditLog();
        audit = capturingAudit;

        // The isolated test bootstrap re-registers the Postgres provider against a
        // standalone configuration that does not carry ConfigureWebHost/UseSetting keys,
        // so the connection host policy is wired directly here through ConfigureServices
        // (which runs after the provider registration and therefore wins the override).
        var options = new ConnectionHostAllowlistOptions
        {
            AllowedHosts = allowedHosts,
            BlockPrivateAddresses = blockPrivateAddresses
        };

        return new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(capturingAudit);

                services.RemoveAll<IConnectionHostAllowlist>();
                services.AddSingleton<IConnectionHostAllowlist>(new ConnectionHostAllowlist(options));
            });
    }

    private static async Task<AuditEvent?> WaitForEventAsync(
        CapturingAuditLog audit,
        Func<AuditEvent, bool> predicate)
    {
        // The governance record is awaited within the request, but the test host may
        // schedule the continuation slightly after the response is observed; poll briefly.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var match = audit.Events.FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(20);
        }

        return audit.Events.FirstOrDefault(predicate);
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<AuditEvent> _events = new();

        public IReadOnlyCollection<AuditEvent> Events => _events.ToArray();

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            _events.Enqueue(auditEvent);
            return Task.FromResult<string?>("audit-test");
        }
    }

    // Create resolves a secret reference before storing it, so the shared test variable holds a usable string.
    private static EnvScope UseResolvableTestSecret()
    {
        const string name = "HONUA_TEST_DB_CONNECTION";
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(
            name,
            "Host=localhost;Port=5432;Database=testdb;Username=testuser;Password=unused;SSL Mode=Require");
        return new EnvScope(name, previous);
    }

    private sealed class EnvScope(string name, string? previous) : IDisposable
    {
        public void Dispose() => Environment.SetEnvironmentVariable(name, previous);
    }

    internal sealed class CapturingConnectionDriver : IConnectionDriver
    {
        public SslMode LastSslMode { get; private set; } = SslMode.Require;

        public int ProbeCount { get; private set; }

        public int LastPort { get; private set; }

        public int LastProbedPort { get; private set; }

        public Npgsql.SslMode? LastProbedSslMode { get; private set; }

        public string Provider => DataProviderNames.Postgis;

        public string BuildConnectionString(ConnectionTarget target)
        {
            LastSslMode = target.SslMode;
            LastPort = target.Port;
            return $"Host=localhost;Port={target.Port};Database=test;Username=test;Password=test;SslMode={target.SslMode}";
        }

        public Task<ConnectionHealthStatus> TestConnectionAsync(
            string connectionString,
            CancellationToken cancellationToken = default)
        {
            ProbeCount++;
            var probed = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
            LastProbedPort = probed.Port;
            LastProbedSslMode = probed.SslMode;
            return Task.FromResult(ConnectionHealthStatus.Healthy);
        }

        // Back to a fresh driver's state, for a host shared across cases.
        public void Reset()
        {
            LastSslMode = SslMode.Require;
            ProbeCount = 0;
            LastPort = 0;
            LastProbedPort = 0;
            LastProbedSslMode = null;
        }
    }

    private static WebAppFixture CreateFixtureWithDriver(IConnectionDriver driver) => CreateFixture()
        .ConfigureServices(services =>
        {
            services.RemoveAll<IConnectionDriverRegistry>();
            services.AddSingleton<IConnectionDriverRegistry>(new ConnectionDriverRegistry([driver]));
        });

    private sealed class FailingConnectionDriver(ConnectionFailureReason reason) : IConnectionDiagnosingDriver
    {
        public string Provider => DataProviderNames.Postgis;

        public string BuildConnectionString(ConnectionTarget target)
            => $"Host={target.Host};Port={target.Port};Database={target.Database};Username={target.Username};Password={target.Password};SslMode={target.SslMode}";

        public Task<ConnectionHealthStatus> TestConnectionAsync(
            string connectionString,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ConnectionHealthStatus.Unhealthy);

        public Task<ConnectionTestOutcome> DiagnoseConnectionAsync(
            string connectionString,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ConnectionTestOutcome.Failed(reason));
    }

    private sealed class AlwaysHealthyConnectionTester : IConnectionHealthTester
    {
        public Task<ConnectionHealthStatus> TestConnectionAsync(string connectionString, CancellationToken cancellationToken = default)
            => Task.FromResult(ConnectionHealthStatus.Healthy);
    }

    private sealed class ThrowingEncryptionService(Exception exception, string failureTrigger) : IConnectionEncryptionService
    {
        private readonly Exception _exception = exception;
        private readonly string _failureTrigger = failureTrigger;

        public Task<byte[]> EncryptConnectionStringAsync(Guid connectionId, string connectionString)
        {
            if (connectionString.Contains(_failureTrigger, StringComparison.Ordinal))
            {
                return Task.FromException<byte[]>(_exception);
            }

            // Any deterministic payload is acceptable for tests that only assert
            // endpoint behavior and do not decrypt persisted connection strings.
            return Task.FromResult(Encoding.UTF8.GetBytes("test-encrypted-payload"));
        }

        public Task<string> DecryptConnectionStringAsync(Guid connectionId, byte[] encryptedData, int keyVersion)
            => Task.FromException<string>(new NotSupportedException());

        public Task<int> GetCurrentKeyVersionAsync()
            => Task.FromResult(1);

        public Task<int> RotateKeyAsync()
            => Task.FromException<int>(new NotSupportedException());

        public Task<bool> ValidateEncryptionAsync()
            => Task.FromResult(false);
    }
}

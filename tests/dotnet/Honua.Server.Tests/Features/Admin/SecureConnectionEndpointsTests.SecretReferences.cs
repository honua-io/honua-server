// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Admin;

public partial class SecureConnectionEndpointsTests
{
    // What an AWS-format JSON secret ({username, password, host, port, engine}) resolves to: no database, no SSL mode.
    private const string AwsFormatSecretConnectionString =
        "Host=localhost;Port=5432;Database=postgres;Username=app;Password=generated-value";

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections/test")]
    public async Task TestDraftConnection_SecretWithoutSslModeUnderSslRequired_ProbesWithRequestedSslMode()
    {
        var driver = new CapturingConnectionDriver();
        var localFixture = SecretFixture(driver, secrets => secrets
            .ResolveDataConnectionSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(AwsFormatSecretConnectionString));
        await localFixture.InitializeAsync();
        try
        {
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            using var request = SecretReferenceRequest("aws-format-draft");
            using var response = await client.PostAsync("/api/v1/admin/connections/test", request);

            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().NotContain("generated-value");
            driver.ProbeCount.Should().Be(1);
            driver.LastProbedSslMode.Should().Be(Npgsql.SslMode.VerifyFull);
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections")]
    public async Task CreateConnection_UnresolvableSecretReference_ReturnsBadRequestAndStoresNothing()
    {
        var driver = new CapturingConnectionDriver();
        var localFixture = SecretFixture(driver, secrets => secrets
            .ResolveDataConnectionSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new RequestSecretReferenceException("lookup failed for a private secret name")));
        await localFixture.InitializeAsync();
        try
        {
            using var client = localFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            const string name = "unresolvable-secret-create";

            using var request = SecretReferenceRequest(name);
            using var response = await client.PostAsync("/api/v1/admin/connections", request);

            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("SecretReference").And.NotContain("private secret name");
            using var scope = localFixture.Services.CreateScope();
            var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
            (await registry.GetAllConnectionsAsync()).Should().NotContain(c => c.Name == name);
            driver.ProbeCount.Should().Be(0);
        }
        finally
        {
            await localFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task DiscoverTables_UnresolvableSecretReference_ReturnsServiceUnavailable()
    {
        await InitializeDefaultApplicationAsync();
        var connection = await _registry.CreateConnectionAsync(UnresolvableSecretConnection("unresolvable-discovery"));

        using var response = await _client.GetAsync($"/api/v1/admin/connections/{connection.ConnectionId}/tables");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("detail").GetString().Should().Be(ConnectionFailureDescriptions.Message(ConnectionFailureReason.CredentialsUnreadable));
        body.Should().NotContain("HONUA_TEST_UNSET_CONNECTION");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/connections/{id}/test")]
    public async Task TestConnection_UnresolvableSecretReference_ReportsCredentialsUnreadable()
    {
        await InitializeDefaultApplicationAsync();
        var connection = await _registry.CreateConnectionAsync(UnresolvableSecretConnection("unresolvable-test"));

        using var response = await _client.PostAsync($"/api/v1/admin/connections/{connection.ConnectionId}/test", null);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var result = JsonSerializer.Deserialize<ApiResponse<ConnectionTestResult>>(body, _jsonOptions)!.Data!;
        result.IsHealthy.Should().BeFalse();
        result.FailureCode.Should().Be("credentials-unreadable");
        result.Message.Should().Be(ConnectionFailureDescriptions.Message(ConnectionFailureReason.CredentialsUnreadable));
    }

    private static WebAppFixture SecretFixture(CapturingConnectionDriver driver, Action<IRequestSecretReferenceResolver> configureSecrets)
    {
        var secrets = Substitute.For<IRequestSecretReferenceResolver>();
        secrets.Evaluate(Arg.Any<string>()).Returns(RequestSecretReferenceDecision.Permitted());
        configureSecrets(secrets);
        return CreateAllowlistFixture(["localhost"], false, out _)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRequestSecretReferenceResolver>();
                services.AddSingleton(secrets);
                services.RemoveAll<IConnectionDriverRegistry>();
                services.AddSingleton<IConnectionDriverRegistry>(new ConnectionDriverRegistry([driver]));
            });
    }

    private static StringContent SecretReferenceRequest(string name) => new(
        JsonSerializer.Serialize(
            new CreateSecureConnectionRequest
            {
                Name = name,
                Host = "localhost",
                Port = 5432,
                SecretReference = "aws:secretsmanager:honua/connections/warehouse",
                SecretType = "aws-secrets-manager",
                SslRequired = true,
                SslMode = "VerifyFull"
            },
            _jsonOptions),
        Encoding.UTF8,
        "application/json");

    private static DataConnection UnresolvableSecretConnection(string name) => DataConnection.CreateWithSecretReference(
        name: $"{name}-{Guid.NewGuid():N}",
        host: DataConnection.SecretReferenceMetadataPlaceholder,
        port: 0,
        databaseName: DataConnection.SecretReferenceMetadataPlaceholder,
        username: DataConnection.SecretReferenceMetadataPlaceholder,
        secretRef: "env:HONUA_TEST_UNSET_CONNECTION",
        secretType: "environment",
        createdBy: "test-user");
}

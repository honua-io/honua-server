// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.ProductionMode;

// Admin authentication on an installed server: no development bypass, keys issued over the API are
// stored in PostgreSQL, and each issue is recorded in the persisted audit log.
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ApiKeyManagement)]
public sealed class ProductionModeAuthenticationTests(ProductionModeHost host) : IClassFixture<ProductionModeHost>
{
    private const string ApiKeysPath = "/api/v1/admin/api-keys";
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/api-keys")]
    [SecurityTest]
    public async Task AdminEndpoint_WithoutAValidKey_IsRefused()
    {
        using var anonymous = host.CreateClient();
        using var unknownKey = host.CreateClient("any-key-the-development-bypass-would-accept");

        (await anonymous.GetAsync(ApiKeysPath)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await unknownKey.GetAsync(ApiKeysPath)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/api-keys")]
    [Endpoint("POST /api/v1/admin/api-keys/{id}/revoke")]
    [SecurityTest]
    public async Task IssuedKey_IsStoredAuditedAndRevocable()
    {
        using var admin = host.CreateClient(WebAppFixture.ProductionAdminPassword);
        var auditRowsBefore = await CountAuditRowsAsync();

        using var created = await admin.PostAsJsonAsync(ApiKeysPath, new CreateAdminApiKeyRequest
        {
            Name = $"production-mode-{Guid.NewGuid():N}",
            Permissions = ["admin:read"],
        }, _json);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var issued = (await created.Content.ReadFromJsonAsync<ApiResponse<AdminApiKeySecretResponse>>(_json))!.Data!;

        (await CountStoredKeysAsync(issued.ApiKey.Id)).Should().Be(1, "the key is stored in the system database");
        using var keyClient = host.CreateClient(issued.Key);
        (await keyClient.GetAsync(ApiKeysPath)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CountAuditRowsAsync()).Should().BeGreaterThan(auditRowsBefore, "issuing a key is recorded in the audit log");

        using var revoked = await admin.PostAsync($"{ApiKeysPath}/{issued.ApiKey.Id}/revoke", content: null);
        revoked.StatusCode.Should().Be(HttpStatusCode.OK);
        (await keyClient.GetAsync(ApiKeysPath)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private Task<long> CountAuditRowsAsync() => CountAsync("SELECT count(*) FROM honua.audit_log");

    private Task<long> CountStoredKeysAsync(Guid keyId)
        => CountAsync("SELECT count(*) FROM honua.admin_api_keys WHERE id = $1", keyId);

    private async Task<long> CountAsync(string sql, params object[] parameters)
    {
        await using var command = host.Fixture.Postgres.DataSource.CreateCommand(sql);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = parameter });
        }

        return (long)(await command.ExecuteScalarAsync())!;
    }
}

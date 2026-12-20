// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public partial class SecureConnectionEndpointsTests
{
    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/connections")]
    [InlineData("999")]
    [InlineData("-1")]
    public async Task CreateConnection_UndefinedSslModeNumber_ReturnsBadRequest(string sslMode)
    {
        await InitializeDefaultApplicationAsync();

        using var response = await _client.PostAsJsonAsync("/api/v1/admin/connections", DraftRequest(sslMode));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Invalid SSL mode", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/connections/test")]
    [InlineData("999")]
    [InlineData("-1")]
    public async Task TestDraftConnection_UndefinedSslModeNumber_ReturnsBadRequest(string sslMode)
    {
        await InitializeDefaultApplicationAsync();

        using var response = await _client.PostAsJsonAsync("/api/v1/admin/connections/test", DraftRequest(sslMode));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Invalid SSL mode", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [IntegrationTheory]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    [InlineData("999")]
    [InlineData("-1")]
    public async Task UpdateConnection_UndefinedSslModeNumber_ReturnsBadRequest(string sslMode)
    {
        await InitializeDefaultApplicationAsync();
        var created = await _registry.CreateConnectionAsync(SecretReferenceConnection($"ssl-mode-{Guid.NewGuid():N}"));

        using var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/connections/{created.ConnectionId}", new { sslRequired = false, sslMode });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Invalid SSL mode", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var stored = await _registry.GetConnectionAsync(created.ConnectionId);
        Assert.Equal(created.SslMode, stored!.SslMode);
    }

    private static CreateSecureConnectionRequest DraftRequest(string sslMode) => new()
    {
        Name = $"ssl-mode-{Guid.NewGuid():N}",
        Host = "localhost",
        Port = 5432,
        DatabaseName = "testdb",
        Username = "testuser",
        Provider = "PostgreSQL",
        Password = "testpassword123",
        SslRequired = false,
        SslMode = sslMode,
    };
}

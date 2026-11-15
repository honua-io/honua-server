// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public partial class SecureConnectionEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/connections/{id}")]
    [Endpoint("POST /api/v1/admin/connections")]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task ManagedDatabase_IsDiscoverableAndProtectedFromMutation()
    {
        await InitializeDefaultApplicationAsync();
        var path = $"/api/v1/admin/connections/{ManagedDataConnection.ConnectionId}";
        using var response = await _client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("name").GetString().Should().Be(ManagedDataConnection.Name);
        data.GetProperty("storageType").GetString().Should().Be("managed");
        data.TryGetProperty("connectionString", out _).Should().BeFalse();
        data.TryGetProperty("password", out _).Should().BeFalse();

        using var update = await _client.PutAsJsonAsync(path, new { description = "replace deployment configuration" });
        update.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await update.Content.ReadAsStringAsync()).Should().Contain("configured by the deployment");
        using var create = await _client.PostAsJsonAsync("/api/v1/admin/connections", new
        {
            name = ManagedDataConnection.Name.ToUpperInvariant(), host = "localhost", port = 5432,
            databaseName = "test", username = "test", password = "test", sslRequired = false, sslMode = "Disable"
        });
        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await create.Content.ReadAsStringAsync()).Should().Contain("reserved by the deployment");
        using var delete = await _client.DeleteAsync(path);
        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var preserved = await _client.GetAsync(path);
        preserved.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}

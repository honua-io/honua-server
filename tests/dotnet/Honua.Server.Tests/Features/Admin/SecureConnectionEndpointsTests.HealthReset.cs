// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public partial class SecureConnectionEndpointsTests
{
    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    public async Task UpdateConnection_TargetChange_ResetsHealthStatusAndCheckTime()
    {
        await InitializeDefaultApplicationAsync();
        var checkedAt = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var created = SecretReferenceConnection($"health-reset-{Guid.NewGuid():N}");
        created.HealthStatus = ConnectionHealthStatus.Healthy;
        created.LastHealthCheck = checkedAt;
        await _registry.CreateConnectionAsync(created);
        // CreateConnectionAsync leaves Postgres defaults; seed health state via UpdateConnectionAsync.
        await _registry.UpdateConnectionAsync(created);
        var seeded = await _registry.GetConnectionAsync(created.ConnectionId);
        Assert.Equal(ConnectionHealthStatus.Healthy, seeded!.HealthStatus);
        Assert.Equal(checkedAt, seeded.LastHealthCheck);

        using var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/connections/{created.ConnectionId}",
            new { host = "new-db.example.internal" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await _registry.GetConnectionAsync(created.ConnectionId);
        Assert.NotNull(stored);
        Assert.Equal(ConnectionHealthStatus.Unknown, stored!.HealthStatus);
        Assert.Null(stored.LastHealthCheck);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    public async Task UpdateConnection_DescriptionOnlyChange_PreservesHealthStatusAndCheckTime()
    {
        await InitializeDefaultApplicationAsync();
        var checkedAt = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var created = SecretReferenceConnection($"health-keep-{Guid.NewGuid():N}");
        created.HealthStatus = ConnectionHealthStatus.Healthy;
        created.LastHealthCheck = checkedAt;
        await _registry.CreateConnectionAsync(created);
        await _registry.UpdateConnectionAsync(created);
        var seeded = await _registry.GetConnectionAsync(created.ConnectionId);
        Assert.Equal(ConnectionHealthStatus.Healthy, seeded!.HealthStatus);
        Assert.Equal(checkedAt, seeded.LastHealthCheck);

        using var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/connections/{created.ConnectionId}",
            new { description = "Updated operator note" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await _registry.GetConnectionAsync(created.ConnectionId);
        Assert.NotNull(stored);
        Assert.Equal(ConnectionHealthStatus.Healthy, stored!.HealthStatus);
        Assert.Equal(checkedAt, stored.LastHealthCheck);
    }
}

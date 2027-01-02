// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class TenantAdminEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "tenant-admin-key";

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public TenantAdminEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tenants")]
    [Endpoint("GET /api/v1/admin/tenants")]
    [Endpoint("GET /api/v1/admin/tenants/{tenantId}")]
    [Endpoint("POST /api/v1/admin/tenants/{tenantId}/suspend")]
    [Endpoint("POST /api/v1/admin/tenants/{tenantId}/resume")]
    [Endpoint("DELETE /api/v1/admin/tenants/{tenantId}")]
    public async Task TenantLifecycle_CreateUseSuspendResumeDelete_CompletesLifecycle()
    {
        var tenantId = $"tenant-{Guid.NewGuid():N}";
        var createPayload = new { tenantId, displayName = "Acme Inc", plan = "pro" };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/tenants", createPayload);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        using (var createDoc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync()))
        {
            createDoc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
            createDoc.RootElement.GetProperty("data").GetProperty("status").GetString().Should().Be("Active");
        }

        var listResponse = await _client.GetAsync("/api/v1/admin/tenants");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var listDoc = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync()))
        {
            listDoc.RootElement.GetProperty("data").ValueKind.Should().Be(JsonValueKind.Array);
        }

        var getResponse = await _client.GetAsync($"/api/v1/admin/tenants/{tenantId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var suspendResponse = await _client.PostAsync($"/api/v1/admin/tenants/{tenantId}/suspend", content: null);
        suspendResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var suspendDoc = JsonDocument.Parse(await suspendResponse.Content.ReadAsStringAsync()))
        {
            suspendDoc.RootElement.GetProperty("data").GetProperty("status").GetString().Should().Be("Suspended");
        }

        // Suspending an already-suspended tenant is an invalid transition (409).
        var suspendAgain = await _client.PostAsync($"/api/v1/admin/tenants/{tenantId}/suspend", content: null);
        suspendAgain.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var resumeResponse = await _client.PostAsync($"/api/v1/admin/tenants/{tenantId}/resume", content: null);
        resumeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var resumeDoc = JsonDocument.Parse(await resumeResponse.Content.ReadAsStringAsync()))
        {
            resumeDoc.RootElement.GetProperty("data").GetProperty("status").GetString().Should().Be("Active");
        }

        var deleteResponse = await _client.DeleteAsync($"/api/v1/admin/tenants/{tenantId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var deleteDoc = JsonDocument.Parse(await deleteResponse.Content.ReadAsStringAsync()))
        {
            deleteDoc.RootElement.GetProperty("data").GetProperty("status").GetString().Should().Be("Deleted");
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tenants")]
    public async Task CreateTenant_Duplicate_ReturnsConflict()
    {
        var tenantId = $"tenant-{Guid.NewGuid():N}";
        var payload = new { tenantId, displayName = "Dup" };

        (await _client.PostAsJsonAsync("/api/v1/admin/tenants", payload)).StatusCode
            .Should().Be(HttpStatusCode.Created);
        (await _client.PostAsJsonAsync("/api/v1/admin/tenants", payload)).StatusCode
            .Should().Be(HttpStatusCode.Conflict);
    }

    [IntegrationTheory]
    [InlineData("../etc/passwd")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("t1'; DROP TABLE honua.layers;--")]
    [InlineData("eval3-t\r\nX-Injected: 1")]
    [InlineData("-leading-dash")]
    [Endpoint("POST /api/v1/admin/tenants")]
    public async Task CreateTenant_WithHostileOrInvalidTenantId_ReturnsBadRequestWithoutPersisting(string tenantId)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/tenants",
            new { tenantId, displayName = "Hostile" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var listResponse = await _client.GetAsync("/api/v1/admin/tenants");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await listResponse.Content.ReadAsStringAsync()).Should().NotContain(tenantId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/tenants/usage")]
    public async Task TenantUsage_ReturnsBillingUsageEnvelope()
    {
        var response = await _client.GetAsync("/api/v1/admin/tenants/usage");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("data").GetProperty("records").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/tenants")]
    public async Task ListTenants_WithProLicense_ReturnsPaymentRequired()
    {
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            });
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateClient(
                options => options.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            using var response = await client.GetAsync("/api/v1/admin/tenants");

            response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tenants")]
    public async Task TenantLifecycle_WithoutDurableCatalog_RefusesWithServiceUnavailable()
    {
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<ITenantCatalog>();
                services.AddSingleton<ITenantCatalog, InMemoryTenantCatalog>();
            });
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateClient(
                options => options.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            using var response = await client.PostAsJsonAsync(
                "/api/v1/admin/tenants",
                new { tenantId = $"ephemeral-{Guid.NewGuid():N}", displayName = "Ephemeral" });

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tenants/{tenantId}/suspend")]
    [Endpoint("DELETE /api/v1/admin/tenants/{tenantId}")]
    public async Task TenantLifecycle_SuspendedAndDeletedTenant_StaysBlockedAcrossFreshCatalogInstance()
    {
        var suspendedId = $"susp-{Guid.NewGuid():N}";
        var deletedId = $"del-{Guid.NewGuid():N}";

        (await _client.PostAsJsonAsync("/api/v1/admin/tenants", new { tenantId = suspendedId, displayName = "Suspended" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await _client.PostAsync($"/api/v1/admin/tenants/{suspendedId}/suspend", content: null))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await _client.PostAsJsonAsync("/api/v1/admin/tenants", new { tenantId = deletedId, displayName = "Deleted" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await _client.DeleteAsync($"/api/v1/admin/tenants/{deletedId}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<IExecutionJobSecretProtector>(static provider => new DataProtectionExecutionJobSecrets(provider));
        services.AddSingleton(_fixture.Services.GetRequiredService<NpgsqlDataSource>());
        services.AddPostgresSharedState(_fixture.Services.GetRequiredService<IConfiguration>());
        services.AddHonuaTenantLifecycle();
        await using var freshProvider = services.BuildServiceProvider();
        var freshCatalog = freshProvider.GetRequiredService<ITenantCatalog>();

        await AssertMiddlewareBlocksAsync(freshCatalog, suspendedId, "tenant_suspended");
        await AssertMiddlewareBlocksAsync(freshCatalog, deletedId, "tenant_deleted");
    }

    private static async Task AssertMiddlewareBlocksAsync(ITenantCatalog catalog, string tenantId, string expectedCode)
    {
        var nextCalled = false;
        var middleware = new TenantStatusEnforcementMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Response.StatusCode = StatusCodes.Status200OK;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITenantContext>(new StubTenantContext(tenantId));
        services.AddSingleton(catalog);
        await using var provider = services.BuildServiceProvider();
        context.RequestServices = provider;

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        document.RootElement.GetProperty("code").GetString().Should().Be(expectedCode);
    }

    private sealed class StubTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId { get; } = tenantId;

        public TenantContextSource Source => TenantContextSource.Claim;

        public bool RequireTenantId(out string resolvedTenantId, out string? reason)
        {
            resolvedTenantId = TenantId!;
            reason = null;
            return true;
        }
    }
}

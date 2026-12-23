// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Services;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Infrastructure;
using NSubstitute;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class OpsAutonomyPolicyEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "ops-autonomy-policy-admin-key";
    private const string Rule = "alert-dispatch-backlog";

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;
    private readonly IOpsWatchdogKillSwitch _watchdog = Substitute.For<IOpsWatchdogKillSwitch>();
    private readonly InMemoryOpsAutonomyPolicyStore _store = new();

    public OpsAutonomyPolicyEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureServices(services =>
            {
                services.RemoveAll<IOpsAutonomyPolicyStore>();
                services.AddSingleton(_store);
                services.AddSingleton(_watchdog);
                services.AddSingleton<OpsAutonomySettingsWriter>();
                services.AddSingleton<IOpsAutonomyPolicyStore>(
                    sp => sp.GetRequiredService<InMemoryOpsAutonomyPolicyStore>());
            })
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting(
                    $"Observability:OpsFindings:Autonomy:Rules:{Rule}:Mode",
                    "AutoApply");
                builder.UseSetting(
                    $"Observability:OpsFindings:Autonomy:Rules:{Rule}:MaxAutoActionsPerWindow",
                    "3");
                builder.UseSetting(
                    $"Observability:OpsFindings:Autonomy:Rules:{Rule}:WindowSeconds",
                    "900");
                builder.UseSetting(
                    $"Observability:OpsFindings:Autonomy:Rules:{Rule}:MaxBlastRadius",
                    "2");
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/autonomy/policies/{rule}")]
    [Endpoint("GET /api/v1/admin/observability/autonomy/policies")]
    public async Task PolicyRead_WithoutRuleConfiguration_KeepsApprovalGatedRuleDiscoverable()
    {
        var fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureServices(services =>
            {
                services.RemoveAll<IOpsAutonomyPolicyStore>();
                services.AddSingleton<IOpsAutonomyPolicyStore, InMemoryOpsAutonomyPolicyStore>();
            })
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            });
        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            var response = await client.GetAsync($"/api/v1/admin/observability/autonomy/policies/{Rule}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("ProposeOnly", document.RootElement.GetProperty("mode").GetString());
            Assert.False(document.RootElement.GetProperty("isPersisted").GetBoolean());

            var listResponse = await client.GetAsync("/api/v1/admin/observability/autonomy/policies");
            Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
            using var listDocument = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
            Assert.Contains(listDocument.RootElement.GetProperty("policies").EnumerateArray(),
                policy => policy.GetProperty("rule").GetString() == Rule);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/autonomy/policies/{rule}")]
    [Endpoint("GET /api/v1/admin/observability/autonomy/policies")]
    public async Task PolicyRead_FreshStore_ReturnsRouteEffectiveConfiguredDefaultAsNotPersisted()
    {
        var getResponse = await _client.GetAsync($"/api/v1/admin/observability/autonomy/policies/{Rule}");

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        using var getDocument = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        var policy = getDocument.RootElement;
        Assert.Equal(Rule, policy.GetProperty("rule").GetString());
        Assert.Equal("AutoApply", policy.GetProperty("mode").GetString());
        Assert.Equal(3, policy.GetProperty("maxAutoActionsPerWindow").GetInt32());
        Assert.Equal(900, policy.GetProperty("windowSeconds").GetInt32());
        Assert.Equal(2, policy.GetProperty("maxBlastRadius").GetInt32());
        Assert.False(policy.GetProperty("isPersisted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, policy.GetProperty("updatedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, policy.GetProperty("updatedBy").ValueKind);

        var listResponse = await _client.GetAsync("/api/v1/admin/observability/autonomy/policies");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listDocument = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
        var listed = Assert.Single(listDocument.RootElement.GetProperty("policies").EnumerateArray(),
            policy => policy.GetProperty("rule").GetString() == Rule);
        Assert.Equal(Rule, listed.GetProperty("rule").GetString());
        Assert.False(listed.GetProperty("isPersisted").GetBoolean());
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/observability/autonomy/policies/{rule}")]
    [Endpoint("GET /api/v1/admin/observability/autonomy/policies/{rule}")]
    [Endpoint("GET /api/v1/admin/observability/autonomy/policies")]
    [Endpoint("PUT /api/v1/admin/observability/autonomy/settings")]
    [Endpoint("GET /api/v1/admin/observability/autonomy/settings")]
    public async Task PolicyCrudAndSettings_RoundTrip()
    {
        var policyResponse = await _client.PutAsJsonAsync(
            $"/api/v1/admin/observability/autonomy/policies/{Rule}",
            new
            {
                mode = "AutoApply",
                maxAutoActionsPerWindow = 2,
                windowSeconds = 600,
                maxBlastRadius = 4,
                reason = "graduated after clean proposals",
            });

        Assert.Equal(HttpStatusCode.OK, policyResponse.StatusCode);
        using var policyDocument = JsonDocument.Parse(await policyResponse.Content.ReadAsStringAsync());
        var policy = policyDocument.RootElement;
        Assert.Equal(Rule, policy.GetProperty("rule").GetString());
        Assert.Equal("AutoApply", policy.GetProperty("mode").GetString());
        Assert.Equal(2, policy.GetProperty("maxAutoActionsPerWindow").GetInt32());
        Assert.Equal(600, policy.GetProperty("windowSeconds").GetInt32());
        Assert.Equal(4, policy.GetProperty("maxBlastRadius").GetInt32());
        Assert.True(policy.GetProperty("isPersisted").GetBoolean());
        Assert.True(policy.TryGetProperty("trackRecord", out _));

        var getResponse = await _client.GetAsync($"/api/v1/admin/observability/autonomy/policies/{Rule}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        using var getDocument = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        Assert.Equal("AutoApply", getDocument.RootElement.GetProperty("mode").GetString());

        var listResponse = await _client.GetAsync("/api/v1/admin/observability/autonomy/policies");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listDocument = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
        var listed = Assert.Single(listDocument.RootElement.GetProperty("policies").EnumerateArray(),
            policy => policy.GetProperty("rule").GetString() == Rule);
        Assert.Equal(Rule, listed.GetProperty("rule").GetString());

        var settingsResponse = await _client.PutAsJsonAsync(
            "/api/v1/admin/observability/autonomy/settings",
            new
            {
                killSwitchEnabled = true,
                reason = "incident freeze",
            });

        Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);
        using var settingsDocument = JsonDocument.Parse(await settingsResponse.Content.ReadAsStringAsync());
        Assert.True(settingsDocument.RootElement.GetProperty("killSwitchEnabled").GetBoolean());

        var getSettingsResponse = await _client.GetAsync("/api/v1/admin/observability/autonomy/settings");
        Assert.Equal(HttpStatusCode.OK, getSettingsResponse.StatusCode);
        using var getSettingsDocument = JsonDocument.Parse(await getSettingsResponse.Content.ReadAsStringAsync());
        Assert.True(getSettingsDocument.RootElement.GetProperty("killSwitchEnabled").GetBoolean());
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/observability/autonomy/settings")]
    public async Task Settings_StopWatchdogFails_ReturnsUnavailableAndRetainsStop()
    {
        _watchdog.SuspendAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("private mode parameter failed")));

        var response = await _client.PutAsJsonAsync(
            "/api/v1/admin/observability/autonomy/settings", new { killSwitchEnabled = true });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("private mode parameter", await response.Content.ReadAsStringAsync());
        Assert.True((await _store.GetSettingsAsync()).KillSwitchEnabled);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/observability/autonomy/settings")]
    public async Task Settings_RestoreWatchdogFails_ReturnsUnavailableAndRetainsStop()
    {
        await _store.SetSettingsAsync(new OpsAutonomySettings { KillSwitchEnabled = true }, "operator");
        _watchdog.ResumeAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("private mode parameter failed")));

        var response = await _client.PutAsJsonAsync(
            "/api/v1/admin/observability/autonomy/settings", new { killSwitchEnabled = false });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("private mode parameter", await response.Content.ReadAsStringAsync());
        Assert.True((await _store.GetSettingsAsync()).KillSwitchEnabled);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/observability/autonomy/policies/{rule}")]
    public async Task PolicyCrud_InvalidMode_ReturnsBadRequest()
    {
        var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/observability/autonomy/policies/{Rule}",
            new { mode = "Autopilot" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

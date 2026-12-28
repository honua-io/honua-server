// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Honua.Server.Features.Admin.EmbedGovernance.Models;
using Honua.Infrastructure.Models;
using Honua.Server.Tests.Features.Console;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ApiKeyManagement)]
public sealed class EmbedGovernanceEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "embed-governance-admin-bootstrap-key";
    private const string EmbedKeyHeader = "X-Honua-Embed-Key";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public EmbedGovernanceEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .UseProcessLocalConsoleState();
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/embed/keys")]
    [Endpoint("GET /api/v1/admin/embed/keys")]
    [Endpoint("GET /api/v1/admin/embed/keys/{id}")]
    public async Task CreateListAndGetEmbedKey_ReturnsScopeAndSecretOnce()
    {
        var created = await CreateKeyAsync("contract-key", ["https://app.example.com"]);

        Assert.StartsWith("embk_", created.Key, StringComparison.Ordinal);
        Assert.Equal("contract-key", created.EmbedKey.Name);
        Assert.Equal("active", created.EmbedKey.Status);
        Assert.Contains("https://app.example.com", created.EmbedKey.Scope.AllowedEmbedOrigins);

        var listResponse = await _client.GetAsync("/api/v1/admin/embed/keys");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var listJson = await listResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain(created.Key, listJson, StringComparison.Ordinal);

        var getResponse = await _client.GetAsync($"/api/v1/admin/embed/keys/{created.EmbedKey.Id}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var fetched = JsonSerializer.Deserialize<ApiResponse<EmbedKeyResponse>>(
            await getResponse.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.Equal(created.EmbedKey.Id, fetched?.Data?.Id);
    }

    [IntegrationTheory]
    [InlineData("99")]
    [InlineData("nonsense")]
    [Endpoint("GET /api/v1/admin/embed/usage")]
    public async Task GetUsage_WithUndefinedGroupBy_ReturnsBadRequest(string groupBy)
    {
        var usage = await _client.GetAsync($"/api/v1/admin/embed/usage?groupBy={groupBy}");

        Assert.Equal(HttpStatusCode.BadRequest, usage.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/embed/keys")]
    public async Task CreateEmbedKey_WithoutAllowedOrigins_ReturnsBadRequest()
    {
        var request = new CreateEmbedKeyRequest
        {
            Name = "no-origins",
            Scope = new EmbedKeyScopeDto { AllowedEmbedOrigins = [] },
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/embed/keys", request, _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("origin", body, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTheory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file://localhost")]
    [InlineData("file:///etc/passwd")]
    [InlineData("*")]
    [InlineData("*.example.com")]
    [InlineData("https://*.example.com")]
    [InlineData("https://app.example.com/path")]
    [InlineData("https://app.example.com/")]
    [InlineData("https://app.example.com?foo=bar")]
    [InlineData("https://app.example.com#frag")]
    [InlineData("https://user@app.example.com")]
    [InlineData("https://app.example.com\r\nX-Injected: 1")]
    [InlineData("https://app.example.com\n")]
    [InlineData("https://app.example.com:")]
    [InlineData("https://app.example.com:0")]
    [InlineData("app.example.com")]
    [InlineData("")]
    [Endpoint("POST /api/v1/admin/embed/keys")]
    public async Task CreateEmbedKey_WithInvalidAllowedOrigin_ReturnsBadRequest(string invalidOrigin)
    {
        var request = new CreateEmbedKeyRequest
        {
            Name = "invalid-origin-key",
            Scope = new EmbedKeyScopeDto { AllowedEmbedOrigins = ["https://valid.example.com", invalidOrigin] },
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/embed/keys", request, _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("origin", body, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTheory]
    [InlineData("https://app.example.com")]
    [InlineData("https://app.example.com:8443")]
    [InlineData("http://localhost:3000")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://[::1]:8080")]
    [Endpoint("POST /api/v1/admin/embed/keys")]
    public async Task CreateEmbedKey_WithValidAllowedOrigin_ReturnsCreated(string validOrigin)
    {
        var created = await CreateKeyAsync("valid-origin-key", [validOrigin]);

        Assert.Contains(validOrigin, created.EmbedKey.Scope.AllowedEmbedOrigins);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/embed/keys/{id}/rotate")]
    public async Task RotateEmbedKey_InvalidatesOldSecret()
    {
        var created = await CreateKeyAsync("rotate-key", ["https://app.example.com"]);

        var response = await _client.PostAsync($"/api/v1/admin/embed/keys/{created.EmbedKey.Id}/rotate", content: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rotated = JsonSerializer.Deserialize<ApiResponse<EmbedKeySecretResponse>>(
            await response.Content.ReadAsStringAsync(), _jsonOptions);

        Assert.NotNull(rotated);
        Assert.NotNull(rotated.Data);
        Assert.NotEqual(created.Key, rotated.Data.Key);

        var oldKeyPolicy = await GetPolicyAsync(created.Key, "https://app.example.com");
        Assert.Equal(HttpStatusCode.Unauthorized, oldKeyPolicy.StatusCode);

        var newKeyPolicy = await GetPolicyAsync(rotated.Data.Key, "https://app.example.com");
        Assert.Equal(HttpStatusCode.OK, newKeyPolicy.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/embed/keys/{id}/revoke")]
    public async Task RevokeEmbedKey_BlocksPolicyIssuance()
    {
        var created = await CreateKeyAsync("revoke-key", ["https://app.example.com"]);

        var revoke = await _client.PostAsync($"/api/v1/admin/embed/keys/{created.EmbedKey.Id}/revoke", content: null);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        var policy = await GetPolicyAsync(created.Key, "https://app.example.com");
        Assert.Equal(HttpStatusCode.Unauthorized, policy.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/embed/policy")]
    public async Task FetchPolicy_AllowedOrigin_ReturnsPolicyWithCorsHeader()
    {
        var created = await CreateKeyAsync("policy-key", ["https://app.example.com"], integrationId: "site-7");

        var response = await GetPolicyAsync(created.Key, "https://app.example.com");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://app.example.com", response.Headers.GetValues("Access-Control-Allow-Origin").Single());

        var policy = JsonSerializer.Deserialize<EmbedPolicyResponse>(
            await response.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.NotNull(policy);
        Assert.Equal("site-7", policy!.IntegrationId);
        Assert.Contains("https://app.example.com", policy.AllowedOrigins);
        Assert.NotEmpty(policy.Capabilities);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/embed/policy")]
    public async Task FetchPolicy_DisallowedOrigin_ReturnsForbidden()
    {
        var created = await CreateKeyAsync("policy-deny-key", ["https://app.example.com"]);

        var response = await GetPolicyAsync(created.Key, "https://evil.example.org");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("OriginNotAllowed", body, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/embed/policy")]
    [Endpoint("POST /api/v1/embed/analytics")]
    [Endpoint("GET /api/v1/admin/embed/usage")]
    public async Task DisallowedOrigin_DoesNotConsumeRateLimitQuotaOrPersistDenialAnalytics()
    {
        var created = await CreateKeyAsync(
            "quota-protect-key",
            ["https://app.example.com"],
            integrationId: "site-quota-protect",
            rateLimit: 1);
        var payload = new IngestEmbedAnalyticsRequest
        {
            Events = [new EmbedAnalyticsEventDto { EventType = "view", Origin = "https://app.example.com" }],
        };

        for (var i = 0; i < 3; i++)
        {
            using var deniedPolicy = await GetPolicyAsync(created.Key, "https://evil.example.org");
            Assert.Equal(HttpStatusCode.Forbidden, deniedPolicy.StatusCode);
            using var deniedAnalytics = await PostAnalyticsAsync(created.Key, payload, origin: "https://evil.example.org");
            Assert.Equal(HttpStatusCode.Forbidden, deniedAnalytics.StatusCode);
        }

        Assert.Equal(0L, await UsageTotalAsync("site-quota-protect"));

        using var allowedPolicy = await GetPolicyAsync(created.Key, "https://app.example.com");
        Assert.Equal(HttpStatusCode.OK, allowedPolicy.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/embed/policy")]
    public async Task FetchPolicy_MissingKey_ReturnsUnauthorized()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/embed/policy");
        request.Headers.Add("Origin", "https://app.example.com");

        using var anonymous = _fixture.CreateClient();
        var response = await anonymous.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    [Endpoint("GET /api/v1/admin/embed/usage")]
    public async Task IngestAnalyticsThenQueryUsage_AggregatesEvents()
    {
        var created = await CreateKeyAsync("analytics-key", ["https://app.example.com"], integrationId: "site-analytics");

        var payload = new IngestEmbedAnalyticsRequest
        {
            Events =
            [
                new EmbedAnalyticsEventDto { EventType = "view", Origin = "https://app.example.com", ServiceId = "services/Roads" },
                new EmbedAnalyticsEventDto { EventType = "search", Origin = "https://app.example.com", ServiceId = "services/Roads" },
            ],
        };

        var ingest = await PostAnalyticsAsync(created.Key, payload);
        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);
        var ingestResult = JsonSerializer.Deserialize<ApiResponse<EmbedAnalyticsIngestResponse>>(
            await ingest.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.Equal(2, ingestResult?.Data?.Accepted);

        var usage = await _client.GetAsync("/api/v1/admin/embed/usage?groupBy=eventType&integrationId=site-analytics");
        Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
        var report = JsonSerializer.Deserialize<ApiResponse<EmbedUsageResponse>>(
            await usage.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.NotNull(report);
        Assert.NotNull(report.Data);
        Assert.True(report.Data.Total >= 2);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/embed/policy")]
    public async Task FetchPolicy_CrossOriginPreflightFromArbitraryOrigin_IsAllowed()
    {
        var created = await CreateKeyAsync("policy-cors-key", ["https://isv.example.com"], integrationId: "site-cors");

        using var anonymous = _fixture.CreateClient();

        // A browser CORS preflight from an arbitrary ISV origin must be permitted; the
        // per-embed-key origin allow-list is enforced by the handler, not by CORS.
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/v1/embed/policy");
        preflight.Headers.Add("Origin", "https://isv.example.com");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", "x-honua-embed-key");
        var preflightResponse = await anonymous.SendAsync(preflight);

        Assert.True(
            preflightResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent,
            $"preflight returned {(int)preflightResponse.StatusCode}");
        Assert.True(
            preflightResponse.Headers.Contains("Access-Control-Allow-Origin"),
            "preflight response missing Access-Control-Allow-Origin");

        var allowedHeaders = preflightResponse.Headers.TryGetValues("Access-Control-Allow-Headers", out var values)
            ? string.Join(",", values)
            : string.Empty;
        Assert.Contains("x-honua-embed-key", allowedHeaders, StringComparison.OrdinalIgnoreCase);

        // The subsequent cross-origin GET succeeds and echoes the approved origin.
        using var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/embed/policy");
        get.Headers.Add(EmbedKeyHeader, created.Key);
        get.Headers.Add("Origin", "https://isv.example.com");
        var getResponse = await anonymous.SendAsync(get);

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal(
            "https://isv.example.com",
            getResponse.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    [Endpoint("GET /api/v1/admin/embed/usage")]
    public async Task IngestAnalytics_BatchWithOneInvalidEvent_PersistsZeroEvents()
    {
        var created = await CreateKeyAsync("analytics-atomic-key", ["https://app.example.com"], integrationId: "site-atomic");

        var payload = new IngestEmbedAnalyticsRequest
        {
            Events =
            [
                new EmbedAnalyticsEventDto { EventType = "view", Origin = "https://app.example.com", ServiceId = "services/Roads" },
                // Invalid: a raw embed key in the payload is rejected by the validator, so the
                // entire batch must be rejected and nothing persisted.
                new EmbedAnalyticsEventDto { EventType = "search", IntegrationId = created.Key },
            ],
        };

        var response = await PostAnalyticsAsync(created.Key, payload);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var usage = await _client.GetAsync("/api/v1/admin/embed/usage?groupBy=eventType&integrationId=site-atomic");
        Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
        var report = JsonSerializer.Deserialize<ApiResponse<EmbedUsageResponse>>(
            await usage.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.NotNull(report);
        Assert.NotNull(report.Data);
        Assert.Equal(0L, report.Data.Total);
    }

    [IntegrationTheory]
    [InlineData(nameof(EmbedAnalyticsEventDto.EventType))]
    [InlineData(nameof(EmbedAnalyticsEventDto.IntegrationId))]
    [InlineData(nameof(EmbedAnalyticsEventDto.TenantId))]
    [InlineData(nameof(EmbedAnalyticsEventDto.Origin))]
    [InlineData(nameof(EmbedAnalyticsEventDto.ServiceId))]
    [InlineData(nameof(EmbedAnalyticsEventDto.LayerId))]
    [InlineData(nameof(EmbedAnalyticsEventDto.DenyReason))]
    [Endpoint("POST /api/v1/embed/analytics")]
    public async Task IngestAnalytics_WithRawKeyInPayload_ReturnsBadRequest(string field)
    {
        var created = await CreateKeyAsync("analytics-redaction-key", ["https://app.example.com"]);

        var payload = new IngestEmbedAnalyticsRequest
        {
            Events =
            [
                new EmbedAnalyticsEventDto
                {
                    EventType = field == nameof(EmbedAnalyticsEventDto.EventType) ? created.Key : "view",
                    IntegrationId = field == nameof(EmbedAnalyticsEventDto.IntegrationId) ? created.Key : null,
                    TenantId = field == nameof(EmbedAnalyticsEventDto.TenantId) ? created.Key : null,
                    Origin = field == nameof(EmbedAnalyticsEventDto.Origin) ? created.Key : null,
                    ServiceId = field == nameof(EmbedAnalyticsEventDto.ServiceId) ? created.Key : null,
                    LayerId = field == nameof(EmbedAnalyticsEventDto.LayerId) ? created.Key : null,
                    DenyReason = field == nameof(EmbedAnalyticsEventDto.DenyReason) ? created.Key : null,
                },
            ],
        };

        var response = await PostAnalyticsAsync(created.Key, payload);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("raw embed key", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(created.Key, body, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    [Endpoint("GET /api/v1/admin/embed/usage")]
    public async Task IngestAnalytics_DisallowedOriginSpoofedIntegrationAndOverCap_AreRejected()
    {
        var created = await CreateKeyAsync("analytics-bound-key", ["https://app.example.com"], integrationId: "site-owner");

        var spoofed = new IngestEmbedAnalyticsRequest
        {
            Events =
            [
                new EmbedAnalyticsEventDto
                {
                    EventType = "view",
                    IntegrationId = "victim",
                    OccurredAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                },
            ],
        };

        var denied = await PostAnalyticsAsync(created.Key, spoofed, origin: "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var deniedBody = await denied.Content.ReadAsStringAsync();
        Assert.Contains("OriginNotAllowed", deniedBody, StringComparison.Ordinal);

        var spoofedFromAllowedOrigin = await PostAnalyticsAsync(created.Key, spoofed, origin: "https://app.example.com");
        Assert.Equal(HttpStatusCode.OK, spoofedFromAllowedOrigin.StatusCode);

        var victimUsage = await _client.GetAsync("/api/v1/admin/embed/usage?groupBy=integration&integrationId=victim");
        Assert.Equal(HttpStatusCode.OK, victimUsage.StatusCode);
        var victimReport = JsonSerializer.Deserialize<ApiResponse<EmbedUsageResponse>>(
            await victimUsage.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.NotNull(victimReport);
        var victimData = victimReport.Data;
        Assert.NotNull(victimData);
        Assert.Equal(0L, victimData.Total);

        var ownerBeforeOverCap = await UsageTotalAsync("site-owner");
        Assert.True(ownerBeforeOverCap >= 1);

        var overCap = new IngestEmbedAnalyticsRequest
        {
            Events = Enumerable.Range(0, 101)
                .Select(_ => new EmbedAnalyticsEventDto { EventType = "view", IntegrationId = "victim" })
                .ToArray(),
        };
        var rejected = await PostAnalyticsAsync(created.Key, overCap, origin: "https://app.example.com");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        Assert.Equal(ownerBeforeOverCap, await UsageTotalAsync("site-owner"));
        Assert.Equal(0L, await UsageTotalAsync("victim"));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    public async Task IngestAnalytics_ServiceScopedKey_AllowsMatchingAndDeniesMismatchedService()
    {
        var serviceScoped = await CreateScopedKeyAsync(
            "analytics-service-scoped",
            new EmbedKeyScopeDto
            {
                AllowedEmbedOrigins = ["https://app.example.com"],
                AllowedServiceOrigins = ["services/Roads"],
                IntegrationId = "site-scoped-svc",
            });

        var okResponse = await PostAnalyticsAsync(serviceScoped.Key, new IngestEmbedAnalyticsRequest
        {
            Events = [new EmbedAnalyticsEventDto { EventType = "view", ServiceId = "services/Roads" }],
        });
        Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);

        var deniedResponse = await PostAnalyticsAsync(serviceScoped.Key, new IngestEmbedAnalyticsRequest
        {
            Events =
            [
                new EmbedAnalyticsEventDto { EventType = "view", ServiceId = "services/Roads" },
                new EmbedAnalyticsEventDto { EventType = "view", ServiceId = "services/Secret" },
            ],
        });
        Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);
        Assert.Contains("ServiceNotAllowed", await deniedResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    public async Task IngestAnalytics_ContentScopedKey_AllowsMatchingAndDeniesMismatchedContent()
    {
        var contentScoped = await CreateScopedKeyAsync(
            "analytics-content-scoped",
            new EmbedKeyScopeDto
            {
                AllowedEmbedOrigins = ["https://app.example.com"],
                AllowedContentIds = ["layer-1"],
                IntegrationId = "site-scoped-content",
            });

        var okContent = await PostAnalyticsAsync(contentScoped.Key, new IngestEmbedAnalyticsRequest
        {
            Events = [new EmbedAnalyticsEventDto { EventType = "view", LayerId = "layer-1" }],
        });
        Assert.Equal(HttpStatusCode.OK, okContent.StatusCode);

        var deniedContent = await PostAnalyticsAsync(contentScoped.Key, new IngestEmbedAnalyticsRequest
        {
            Events = [new EmbedAnalyticsEventDto { EventType = "view", LayerId = "layer-other" }],
        });
        Assert.Equal(HttpStatusCode.Forbidden, deniedContent.StatusCode);
        Assert.Contains("ContentNotAllowed", await deniedContent.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private async Task<EmbedKeySecretResponse> CreateScopedKeyAsync(string name, EmbedKeyScopeDto scope)
    {
        var request = new CreateEmbedKeyRequest
        {
            Name = name,
            Scope = scope,
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/embed/keys", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var result = JsonSerializer.Deserialize<ApiResponse<EmbedKeySecretResponse>>(
            await response.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        return result.Data;
    }

    private async Task<EmbedKeySecretResponse> CreateKeyAsync(
        string name,
        IReadOnlyList<string> origins,
        string? integrationId = null,
        int rateLimit = 0)
    {
        var request = new CreateEmbedKeyRequest
        {
            Name = name,
            Scope = new EmbedKeyScopeDto
            {
                AllowedEmbedOrigins = origins,
                IntegrationId = integrationId,
                RateLimitRequestsPerWindow = rateLimit,
            },
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/embed/keys", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var result = JsonSerializer.Deserialize<ApiResponse<EmbedKeySecretResponse>>(
            await response.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.NotNull(result);
        Assert.NotNull(result.Data);
        return result.Data;
    }

    private async Task<HttpResponseMessage> GetPolicyAsync(string embedKey, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/embed/policy");
        request.Headers.Add(EmbedKeyHeader, embedKey);
        request.Headers.Add("Origin", origin);
        using var anonymous = _fixture.CreateClient();
        return await anonymous.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PostAnalyticsAsync(
        string embedKey,
        IngestEmbedAnalyticsRequest payload,
        string? origin = "https://app.example.com")
    {
        var json = JsonSerializer.Serialize(payload, _jsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/embed/analytics")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(EmbedKeyHeader, embedKey);
        if (!string.IsNullOrWhiteSpace(origin))
        {
            request.Headers.Add("Origin", origin);
        }

        using var anonymous = _fixture.CreateClient();
        return await anonymous.SendAsync(request);
    }

    private async Task<long> UsageTotalAsync(string integrationId)
    {
        var usage = await _client.GetAsync(
            $"/api/v1/admin/embed/usage?groupBy=integration&integrationId={integrationId}");
        Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
        var report = JsonSerializer.Deserialize<ApiResponse<EmbedUsageResponse>>(
            await usage.Content.ReadAsStringAsync(), _jsonOptions);
        Assert.NotNull(report);
        var data = report.Data;
        Assert.NotNull(data);
        return data.Total;
    }
}

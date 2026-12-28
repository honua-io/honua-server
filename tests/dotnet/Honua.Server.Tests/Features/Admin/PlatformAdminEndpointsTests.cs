// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class PlatformAdminEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // --- License Status ---

    [IntegrationTest]
    [Operation(Operations.License)]
    [Endpoint("GET /api/v1/admin/license/status")]
    public async Task GetLicenseStatus_ReturnsValidResponse()
    {
        var response = await _client.GetAsync("/api/v1/admin/license/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = document.RootElement.GetProperty("data");
        data.GetProperty("edition").GetString().Should().NotBeNullOrEmpty();
        data.GetProperty("isValid").GetBoolean().Should().BeTrue();
    }

    // --- License Entitlements ---

    [IntegrationTest]
    [Operation(Operations.License)]
    [Endpoint("GET /api/v1/admin/license/features")]
    public async Task GetLicenseEntitlements_ReturnsFeatureList()
    {
        var response = await _client.GetAsync("/api/v1/admin/license/features");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = document.RootElement.GetProperty("data");
        data.GetProperty("edition").GetString().Should().NotBeNullOrEmpty();

        var features = data.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        // Each feature should have required properties
        var firstFeature = features[0];
        firstFeature.GetProperty("key").GetString().Should().NotBeNullOrEmpty();
        firstFeature.GetProperty("displayName").GetString().Should().NotBeNullOrEmpty();
        firstFeature.GetProperty("category").GetString().Should().NotBeNullOrEmpty();
        firstFeature.GetProperty("minimumEdition").GetString().Should().NotBeNullOrEmpty();
        firstFeature.TryGetProperty("isEnabled", out _).Should().BeTrue();
        firstFeature.TryGetProperty("upgradeRequired", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("DELETE /api/v1/admin/performance/enhanced/cache/invalidate")]
    public async Task InvalidateEnhancedPerformanceCache_WithoutPattern_Returns400()
    {
        var response = await _client.DeleteAsync("/api/v1/admin/performance/enhanced/cache/invalidate");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Performance)]
    [Endpoint("GET /api/v1/admin/performance/enhanced/database/query-performance")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/database/slow-queries")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/resources/tracking")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/resources/potential-leaks")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/exceptions/statistics")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/exceptions/recent")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/cache/statistics")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/cache/effectiveness")]
    [Endpoint("GET /api/v1/admin/performance/enhanced/summary")]
    public async Task GetEnhancedPerformanceEndpoints_ReturnOk()
    {
        const string prefix = "/api/v1/admin/performance/enhanced";
        var endpoints = new[]
        {
            "/api/v1/admin/performance/enhanced/database/query-performance",
            "/api/v1/admin/performance/enhanced/database/slow-queries",
            "/api/v1/admin/performance/enhanced/resources/tracking",
            "/api/v1/admin/performance/enhanced/resources/potential-leaks",
            "/api/v1/admin/performance/enhanced/exceptions/statistics",
            "/api/v1/admin/performance/enhanced/exceptions/recent",
            "/api/v1/admin/performance/enhanced/cache/statistics",
            "/api/v1/admin/performance/enhanced/cache/effectiveness",
            "/api/v1/admin/performance/enhanced/summary"
        };

        foreach (var endpoint in endpoints)
        {
            using var response = await _client.GetAsync(endpoint);
            var responseBody = await response.Content.ReadAsStringAsync();
            var allowedMethods = response.Headers.TryGetValues("Allow", out var headerValues)
                ? string.Join(',', headerValues)
                : "<none>";
            response.StatusCode.Should().Be(
                HttpStatusCode.OK,
                "enhanced performance endpoint {0} should support GET (Allow: {1}, Body: {2})",
                endpoint,
                allowedMethods,
                responseBody);

            using var document = JsonDocument.Parse(responseBody);
            AssertEnhancedPerformancePayload(endpoint[prefix.Length..], document.RootElement);
        }
    }

    private static void AssertEnhancedPerformancePayload(string route, JsonElement root)
    {
        root.ValueKind.Should().Be(JsonValueKind.Object, route);
        switch (route)
        {
            case "/database/query-performance":
                AssertQueryPerformancePayload(root);
                break;
            case "/database/slow-queries":
                AssertArrayCountMatchesTotal(root, "slowQueries");
                break;
            case "/resources/tracking":
                AssertResourceTrackingPayload(root);
                break;
            case "/resources/potential-leaks":
                AssertArrayCountMatchesTotal(root, "potentialLeaks");
                break;
            case "/exceptions/statistics":
                AssertExceptionStatisticsPayload(root);
                break;
            case "/exceptions/recent":
                AssertArrayCountMatchesTotal(root, "exceptions");
                break;
            case "/cache/statistics":
                AssertCacheStatisticsPayload(root);
                break;
            case "/cache/effectiveness":
                AssertCacheEffectivenessPayload(root);
                break;
            case "/summary":
                root.GetProperty("overallHealthScore").GetDouble().Should().BeInRange(0d, 100d);
                root.GetProperty("cacheStatistics").GetProperty("hitRatio").GetDouble().Should().BeInRange(0d, 1d);
                root.GetProperty("collectedAt").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(-5));
                break;
            default:
                throw new InvalidOperationException($"Unexpected route: {route}");
        }
    }

    private static void AssertQueryPerformancePayload(JsonElement root)
    {
        var totalQueries = root.GetProperty("totalQueries").GetInt64();
        totalQueries.Should().BeGreaterOrEqualTo(0);
        root.GetProperty("slowQueries").GetInt64().Should().BeInRange(0, totalQueries);
        root.GetProperty("failedQueries").GetInt64().Should().BeInRange(0, totalQueries);
        root.GetProperty("byQueryType").ValueKind.Should().Be(JsonValueKind.Object);
    }

    private static void AssertResourceTrackingPayload(JsonElement root)
    {
        root.GetProperty("trackedResources").GetInt32().Should().BeGreaterOrEqualTo(0);
        root.GetProperty("disposedResources").GetInt64().Should().BeGreaterOrEqualTo(0);
        root.GetProperty("potentialLeaks").GetInt32().Should().BeGreaterOrEqualTo(0);
        root.GetProperty("byResourceType").ValueKind.Should().Be(JsonValueKind.Object);
    }

    private static void AssertExceptionStatisticsPayload(JsonElement root)
    {
        var totalExceptions = root.GetProperty("totalExceptions").GetInt64();
        totalExceptions.Should().BeGreaterOrEqualTo(0);
        root.GetProperty("criticalExceptions").GetInt64().Should().BeInRange(0, totalExceptions);
        root.GetProperty("byCategory").ValueKind.Should().Be(JsonValueKind.Object);
        root.GetProperty("bySeverity").ValueKind.Should().Be(JsonValueKind.Object);
        root.GetProperty("mostCommonTypes").ValueKind.Should().Be(JsonValueKind.Array);
    }

    private static void AssertCacheStatisticsPayload(JsonElement root)
    {
        var hits = root.GetProperty("cacheHits").GetInt64();
        var misses = root.GetProperty("cacheMisses").GetInt64();
        root.GetProperty("totalRequests").GetInt64().Should().BeGreaterOrEqualTo(hits + misses);
        root.GetProperty("hitRatio").GetDouble().Should().BeInRange(0d, 1d);
    }

    private static void AssertCacheEffectivenessPayload(JsonElement root)
    {
        root.GetProperty("topAccessedKeys").ValueKind.Should().Be(JsonValueKind.Array);
        root.GetProperty("lowEfficiencyKeys").ValueKind.Should().Be(JsonValueKind.Array);
        root.GetProperty("largestItems").ValueKind.Should().Be(JsonValueKind.Array);
        root.GetProperty("evictionMetrics").ValueKind.Should().Be(JsonValueKind.Object);
    }

    private static void AssertArrayCountMatchesTotal(JsonElement root, string arrayProperty)
    {
        var items = root.GetProperty(arrayProperty);
        items.ValueKind.Should().Be(JsonValueKind.Array);
        root.GetProperty("totalCount").GetInt32().Should().Be(items.GetArrayLength());
        root.GetProperty("collectedAt").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [IntegrationTest]
    [Operation(Operations.Performance)]
    [Endpoint("POST /api/v1/admin/performance/enhanced/resources/scan-leaks")]
    public async Task ScanEnhancedPerformanceResourceLeaks_ReturnsOk()
    {
        var response = await _client.PostAsync("/api/v1/admin/performance/enhanced/resources/scan-leaks", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        root.GetProperty("resourcesScanned").GetInt32().Should().BeGreaterThanOrEqualTo(0);
        root.GetProperty("leaksDetected").GetInt32().Should().BeGreaterThanOrEqualTo(0);
        root.GetProperty("detectedLeaks").ValueKind.Should().Be(JsonValueKind.Array);
    }

    // --- License Upload ---

    [IntegrationTest]
    [Operation(Operations.License)]
    [Endpoint("POST /api/v1/admin/license/upload")]
    public async Task UploadLicense_WhenAdminUploadDisabled_Returns400()
    {
        using var content = new StringContent("fake-license-data");
        var response = await _client.PostAsync("/api/v1/admin/license/upload", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();

        var data = document.RootElement.GetProperty("data");
        data.GetProperty("success").GetBoolean().Should().BeFalse();
        data.GetProperty("message").GetString().Should().Contain("License upload is disabled");
    }

    // --- Identity Providers ---

    [IntegrationTest]
    [Operation(Operations.Identity)]
    [Endpoint("GET /api/v1/admin/identity/providers")]
    public async Task GetIdentityProviders_ReturnsProviderList()
    {
        var response = await _client.GetAsync("/api/v1/admin/identity/providers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = document.RootElement.GetProperty("data");
        data.TryGetProperty("enabled", out _).Should().BeTrue();
        data.TryGetProperty("providers", out _).Should().BeTrue();
    }

    // --- Identity Provider Test ---

    [IntegrationTest]
    [Operation(Operations.Identity)]
    [Endpoint("GET /api/v1/admin/identity/providers/{providerType}/test")]
    public async Task TestIdentityProvider_UnknownProvider_ReturnsUnreachable()
    {
        var response = await _client.GetAsync("/api/v1/admin/identity/providers/UnknownProvider/test");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = document.RootElement.GetProperty("data");
        data.GetProperty("providerType").GetString().Should().Be("UnknownProvider");
        data.GetProperty("isReachable").GetBoolean().Should().BeFalse();
        data.GetProperty("errorMessage").GetString().Should().Contain("not configured");
    }

    [UnitTest]
    [Operation(Operations.Identity)]
    public async Task TestIdentityProvider_WhenDiscoveryFails_ReturnsSanitizedError()
    {
        var method = typeof(IdentityAdminEndpoints).GetMethod(
            "HandleTestProvider",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        using var httpClientFactory = new ThrowingHttpClientFactory(new HttpRequestException("dns failure"));
        var resultTask = method!.Invoke(
            null,
            [
                "Generic",
                Options.Create(new OidcAuthenticationOptions
                {
                    Enabled = true,
                    Generic = new GenericOidcProviderOptions
                    {
                        Enabled = true,
                        // Use a publicly-resolvable authority so the SSRF pre-check
                        // (added with the platform-audit hardening) passes and the
                        // discovery HTTP call is actually reached; the throwing
                        // client factory then exercises the sanitized-error path.
                        Authority = "https://example.com",
                        ClientId = "generic-client-id",
                        ClientSecret = "generic-secret-value-minimum-length",
                        DisplayName = "External Provider"
                    }
                }),
                httpClientFactory,
                NullLogger<IdentityAdminEndpoints.IdentityAdminEndpointsLog>.Instance,
                CancellationToken.None
            ]) as Task<IResult>;

        Assert.NotNull(resultTask);
        var result = await resultTask;

        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("isReachable").GetBoolean().Should().BeFalse();
        data.GetProperty("errorMessage").GetString().Should().Be("Identity provider discovery request failed.");
    }

    [UnitTest]
    [Operation(Operations.Identity)]
    public async Task ReadDiscoveryIssuerAsync_Exceeding64KbLimit_ThrowsHttpRequestException()
    {
        using var oversized = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[65_537]),
        };

        var act = () => IdentityAdminEndpoints.ReadDiscoveryIssuerAsync(oversized, CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [UnitTest]
    [Operation(Operations.Identity)]
    public async Task ReadDiscoveryIssuerAsync_DeeplyNestedJson_ReturnsNullWithoutThrowing()
    {
        var nested = new string('[', 20) + "0" + new string(']', 20);
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"issuer":"https://idp.example","nested":{{nested}}}"""),
        };

        var issuer = await IdentityAdminEndpoints.ReadDiscoveryIssuerAsync(response, CancellationToken.None);

        issuer.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Identity)]
    public async Task ReadDiscoveryIssuerAsync_ValidBoundedDocument_ReturnsIssuer()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"issuer":"https://idp.example"}"""),
        };

        var issuer = await IdentityAdminEndpoints.ReadDiscoveryIssuerAsync(response, CancellationToken.None);

        issuer.Should().Be("https://idp.example");
    }

    // --- Cache Status ---

    [IntegrationTest]
    [Operation(Operations.Cache)]
    [Endpoint("GET /api/v1/admin/cache/status")]
    public async Task GetCacheStatus_ReturnsHealthInfo()
    {
        var response = await _client.GetAsync("/api/v1/admin/cache/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = document.RootElement.GetProperty("data");
        data.TryGetProperty("isHealthy", out _).Should().BeTrue();
        data.TryGetProperty("isUsingFallback", out _).Should().BeTrue();
        data.TryGetProperty("timestamp", out _).Should().BeTrue();
    }

    // --- Cache Invalidation ---

    [IntegrationTest]
    [Operation(Operations.Cache)]
    [Endpoint("POST /api/v1/admin/cache/invalidate")]
    public async Task InvalidateCache_OgcMetadataScope_ReturnsSuccess()
    {
        var payload = new { scope = "ogc-metadata" };
        var response = await _client.PostAsJsonAsync("/api/v1/admin/cache/invalidate", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = document.RootElement.GetProperty("data");
        data.GetProperty("success").GetBoolean().Should().BeTrue();
        data.GetProperty("scope").GetString().Should().Be("ogc-metadata");
    }

    [IntegrationTest]
    [Operation(Operations.Cache)]
    [Endpoint("POST /api/v1/admin/cache/invalidate")]
    public async Task InvalidateCache_AllScope_ReturnsSuccess()
    {
        var payload = new { scope = "all" };
        var response = await _client.PostAsJsonAsync("/api/v1/admin/cache/invalidate", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Cache)]
    [Endpoint("POST /api/v1/admin/cache/invalidate")]
    public async Task InvalidateCache_LayerScope_WithoutIds_Returns400()
    {
        var payload = new { scope = "layer" };
        var response = await _client.PostAsJsonAsync("/api/v1/admin/cache/invalidate", payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Cache)]
    [Endpoint("POST /api/v1/admin/cache/invalidate")]
    public async Task InvalidateCache_ServiceScope_WithoutServiceId_Returns400()
    {
        var payload = new { scope = "service" };
        var response = await _client.PostAsJsonAsync("/api/v1/admin/cache/invalidate", payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Cache)]
    [Endpoint("POST /api/v1/admin/cache/invalidate")]
    public async Task InvalidateCache_InvalidScope_Returns400()
    {
        var payload = new { scope = "invalid-scope" };
        var response = await _client.PostAsJsonAsync("/api/v1/admin/cache/invalidate", payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // --- Geocoding Providers ---

    [IntegrationTest]
    [Operation(Operations.GeocodingAdmin)]
    [Endpoint("GET /api/v1/admin/geocoding/providers")]
    public async Task GetGeocodingProviders_ReturnsProviderList()
    {
        var response = await _client.GetAsync("/api/v1/admin/geocoding/providers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = document.RootElement.GetProperty("data");
        data.TryGetProperty("failoverEnabled", out _).Should().BeTrue();
        data.TryGetProperty("providers", out _).Should().BeTrue();
    }

    // --- Feature Overview ---

    [IntegrationTest]
    [Operation(Operations.Features)]
    [Endpoint("GET /api/v1/admin/features")]
    public async Task GetFeatureOverview_ReturnsEditionAndFeatures()
    {
        var response = await _client.GetAsync("/api/v1/admin/features");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = document.RootElement.GetProperty("data");
        data.GetProperty("currentEdition").GetString().Should().NotBeNullOrEmpty();

        var features = data.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        // Each feature should have the expected structure
        var firstFeature = features[0];
        firstFeature.GetProperty("key").GetString().Should().NotBeNullOrEmpty();
        firstFeature.GetProperty("displayName").GetString().Should().NotBeNullOrEmpty();
        firstFeature.GetProperty("category").GetString().Should().NotBeNullOrEmpty();
        firstFeature.GetProperty("description").GetString().Should().NotBeNullOrEmpty();
        firstFeature.TryGetProperty("isEnabled", out _).Should().BeTrue();
        firstFeature.GetProperty("minimumEdition").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Features)]
    [Endpoint("GET /api/v1/admin/features")]
    public async Task GetFeatureOverview_ReturnsCapabilityRegistryProjection()
    {
        var response = await _client.GetAsync("/api/v1/admin/features");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");

        // T8: the read-only projection of the unified capability registry.
        var capabilities = data.GetProperty("capabilities");
        capabilities.GetArrayLength().Should().BeGreaterThan(0);

        // Each capability carries id + kind + maturity + resolved enabled state.
        var firstCapability = capabilities[0];
        firstCapability.GetProperty("id").GetString().Should().NotBeNullOrEmpty();
        firstCapability.GetProperty("kind").GetString().Should().NotBeNullOrEmpty();
        firstCapability.GetProperty("maturity").GetString().Should().NotBeNullOrEmpty();
        firstCapability.TryGetProperty("enabled", out _).Should().BeTrue();

        // Every disabled capability must carry a machine-readable reason code, and
        // every enabled one must omit it (WhenWritingNull) — operators can always
        // see WHY a capability is off.
        foreach (var capability in capabilities.EnumerateArray())
        {
            var enabled = capability.GetProperty("enabled").GetBoolean();
            var hasReason = capability.TryGetProperty("reasonCode", out var reason)
                && reason.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(reason.GetString());

            if (enabled)
            {
                hasReason.Should().BeFalse("an enabled capability has no disable reason");
            }
            else
            {
                hasReason.Should().BeTrue("a disabled capability must explain why");
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.Features)]
    [Endpoint("GET /api/v1/admin/features")]
    public async Task GetFeatureOverview_ProEdition_ShowsUpgradeMessagesForEnterprise()
    {
        var response = await _client.GetAsync("/api/v1/admin/features");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        var features = data.GetProperty("features");

        // Find an Enterprise-only feature - it should show upgrade message since default config is Pro
        var enterpriseFeature = features.EnumerateArray()
            .FirstOrDefault(feature => feature.GetProperty("minimumEdition").GetString() == "Enterprise");

        enterpriseFeature.ValueKind.Should().NotBe(
            JsonValueKind.Undefined,
            "the feature catalog should contain Enterprise features");
        enterpriseFeature.GetProperty("isEnabled").GetBoolean().Should().BeFalse();
        enterpriseFeature.GetProperty("upgradeMessage").GetString().Should().Contain("Requires Enterprise");
    }

    private sealed class ThrowingHttpClientFactory(Exception exception) : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient _client = new(new ThrowingHttpMessageHandler(exception));

        public HttpClient CreateClient(string name) => _client;

        public void Dispose()
        {
            _client.Dispose();
        }

        private sealed class ThrowingHttpMessageHandler(Exception exception) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromException<HttpResponseMessage>(exception);
        }
    }
}

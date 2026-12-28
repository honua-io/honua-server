// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Geocoding.Features.Geocoding;
using Honua.Geocoding.Features.Geocoding.Domain;
using CoreGeocodeProvider = Honua.Geocoding.Features.Geocoding.Abstractions.IGeocodeProvider;
using CoreGeocodeProviderCapabilities = Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderCapabilities;
using CoreGeocodeProviderHealth = Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderHealth;
using CoreGeocodeCandidate = Honua.Geocoding.Features.Geocoding.Domain.GeocodeCandidate;
using CoreForwardGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.ForwardGeocodeRequest;
using CoreReverseGeocodeMatch = Honua.Geocoding.Features.Geocoding.Domain.ReverseGeocodeMatch;
using CoreReverseGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.ReverseGeocodeRequest;
using CoreSuggestGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.SuggestGeocodeRequest;
using CoreBatchGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.BatchGeocodeRequest;
using CoreGeocodeSuggestion = Honua.Geocoding.Features.Geocoding.Domain.GeocodeSuggestion;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Geocoding;

[Protocol(TestProtocols.Geocoding)]
public sealed class GeocodingEntitlementGateTests
{
    private static readonly CoreGeocodeProviderCapabilities BatchCapableCapabilities = new(
        SupportsSuggest: true,
        SupportsBatch: true,
        SupportsStructuredInput: false,
        SupportsBiasing: false);

    private const string ProviderDiagnostic = "fixture provider credential diagnostic";
    private const string ReverseForm = "location=-77.03655,38.89768&f=json";

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [InlineData("GET", "World/")]
    [InlineData("POST", "World/")]
    [InlineData("GET", "")]
    [InlineData("POST", "")]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/reverseGeocode")]
    [Endpoint("POST /rest/services/{locatorName}/GeocodeServer/reverseGeocode")]
    [Endpoint("GET /rest/services/GeocodeServer/reverseGeocode")]
    [Endpoint("POST /rest/services/GeocodeServer/reverseGeocode")]
    [SecurityTest]
    public async Task ReverseGeocode_ProviderAuthenticationDenied_HidesProviderDiagnostic(string method, string locator)
    {
        var provider = new FakeGeocodeProvider(BatchCapableCapabilities)
        {
            ReverseFailure = new GeocodeAuthenticationException(ProviderDiagnostic)
        };
        using var factory = CreateFactory(devGrantEdition: null, provider);
        using var client = factory.CreateClient();

        using var request = CreateGeocodeRequest(method, $"/rest/services/{locator}GeocodeServer/reverseGeocode", ReverseForm);
        using var response = await client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var error = document.RootElement.GetProperty("error");
        Assert.Equal(499, error.GetProperty("code").GetInt32());
        Assert.Equal("Unauthorized", error.GetProperty("message").GetString());
        Assert.DoesNotContain(ProviderDiagnostic, body, StringComparison.Ordinal);
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [InlineData("GET", "World/")]
    [InlineData("POST", "World/")]
    [InlineData("GET", "")]
    [InlineData("POST", "")]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/reverseGeocode")]
    [Endpoint("POST /rest/services/{locatorName}/GeocodeServer/reverseGeocode")]
    [Endpoint("GET /rest/services/GeocodeServer/reverseGeocode")]
    [Endpoint("POST /rest/services/GeocodeServer/reverseGeocode")]
    public async Task ReverseGeocode_NoProviderMatch_ReturnsNotFound(string method, string locator)
    {
        var provider = new FakeGeocodeProvider(BatchCapableCapabilities) { ReturnNoReverseMatch = true };
        using var factory = CreateFactory(devGrantEdition: null, provider);
        using var client = factory.CreateClient();

        using var request = CreateGeocodeRequest(method, $"/rest/services/{locator}GeocodeServer/reverseGeocode", ReverseForm);
        using var response = await client.SendAsync(request);

        await response.AssertGeoServicesErrorAsync(404);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("No matching address was found for the supplied location.", body, StringComparison.Ordinal);
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [InlineData("GET", "World/")]
    [InlineData("POST", "World/")]
    [InlineData("GET", "")]
    [InlineData("POST", "")]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/geocodeAddresses")]
    [Endpoint("POST /rest/services/{locatorName}/GeocodeServer/geocodeAddresses")]
    [Endpoint("GET /rest/services/GeocodeServer/geocodeAddresses")]
    [Endpoint("POST /rest/services/GeocodeServer/geocodeAddresses")]
    [SecurityTest]
    public async Task BatchGeocode_EntitlementDenied_DoesNotCallProvider(string method, string locator)
    {
        var provider = new FakeGeocodeProvider(BatchCapableCapabilities);
        using var factory = CreateFactory(devGrantEdition: "Pro", provider);
        using var client = factory.CreateClient();
        var records = """[{"attributes":{"SingleLine":"1600 Pennsylvania Ave NW"}}]""";

        using var request = CreateGeocodeRequest(
            method, $"/rest/services/{locator}GeocodeServer/geocodeAddresses", $"records={Uri.EscapeDataString(records)}&f=json");
        using var response = await client.SendAsync(request);

        await response.AssertGeoServicesErrorAsync(402);
        Assert.Equal(0, provider.BatchCalls);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/geocodeAddresses")]
    public async Task BatchGeocode_WithoutEntitlement_Returns402WithEntitlementDetail()
    {
        using var factory = CreateFactory(devGrantEdition: null);
        using var client = factory.CreateClient();

        var records = """[{"attributes":{"SingleLine":"1600 Pennsylvania Ave NW"}}]""";
        using var response = await client.GetAsync(
            $"/rest/services/World/GeocodeServer/geocodeAddresses?records={Uri.EscapeDataString(records)}&f=json");

        await response.AssertGeoServicesErrorAsync(402);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("geocoding.batch", body, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{locatorName}/GeocodeServer/geocodeAddresses")]
    public async Task BatchGeocode_Post_WithoutEntitlement_Returns402WithEntitlementDetail()
    {
        using var factory = CreateFactory(devGrantEdition: null);
        using var client = factory.CreateClient();

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["records"] = """[{"attributes":{"SingleLine":"1600 Pennsylvania Ave NW"}}]""",
            ["f"] = "json"
        });
        using var response = await client.PostAsync("/rest/services/World/GeocodeServer/geocodeAddresses", content);

        await response.AssertGeoServicesErrorAsync(402);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("geocoding.batch", body, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/GeocodeServer/geocodeAddresses")]
    public async Task BatchGeocode_Alias_WithoutEntitlement_Returns402()
    {
        using var factory = CreateFactory(devGrantEdition: null);
        using var client = factory.CreateClient();

        var records = """[{"attributes":{"SingleLine":"1600 Pennsylvania Ave NW"}}]""";
        using var response = await client.GetAsync(
            $"/rest/services/GeocodeServer/geocodeAddresses?records={Uri.EscapeDataString(records)}&f=json");

        await response.AssertGeoServicesErrorAsync(402);
        Assert.Contains("geocoding.batch", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/geocodeAddresses")]
    public async Task BatchGeocode_WithProEntitlement_StillReturns402()
    {
        // Batch is Enterprise (ADR-0024's volume/enterprise geocoding workload), not Pro: the
        // "Pro-is-not-enough" shape applies here too.
        using var factory = CreateFactory(devGrantEdition: "Pro");
        using var client = factory.CreateClient();

        var records = """[{"attributes":{"SingleLine":"1600 Pennsylvania Ave NW"}}]""";
        using var response = await client.GetAsync(
            $"/rest/services/World/GeocodeServer/geocodeAddresses?records={Uri.EscapeDataString(records)}&f=json");

        await response.AssertGeoServicesErrorAsync(402);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/geocodeAddresses")]
    public async Task BatchGeocode_WithEnterpriseEntitlement_ReachesEndpoint()
    {
        using var factory = CreateFactory(devGrantEdition: "Enterprise");
        using var client = factory.CreateClient();

        var records = """[{"attributes":{"SingleLine":"1600 Pennsylvania Ave NW"}}]""";
        using var response = await client.GetAsync(
            $"/rest/services/World/GeocodeServer/geocodeAddresses?records={Uri.EscapeDataString(records)}&f=json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(payload.RootElement.TryGetProperty("locations", out var locations));
        Assert.Equal(1, locations.GetArrayLength());
        Assert.Equal("1600 Pennsylvania Ave NW", locations[0].GetProperty("address").GetString());
        Assert.Equal(-77.03655, locations[0].GetProperty("location").GetProperty("x").GetDouble(), 5);
        Assert.Equal(38.89768, locations[0].GetProperty("location").GetProperty("y").GetDouble(), 5);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/findAddressCandidates")]
    public async Task ForwardGeocode_WithoutAnyLicense_Succeeds()
    {
        // Forward geocoding is Community now — no license/entitlement service configured
        // at all must still reach the endpoint.
        using var factory = CreateFactory(devGrantEdition: null);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/services/World/GeocodeServer/findAddressCandidates?singleLine=1600+Pennsylvania+Ave+NW&f=json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var candidates = payload.RootElement.GetProperty("candidates");
        Assert.Equal(1, candidates.GetArrayLength());
        Assert.Equal("1600 Pennsylvania Ave NW", candidates[0].GetProperty("address").GetString());
        Assert.Equal(-77.03655, candidates[0].GetProperty("location").GetProperty("x").GetDouble(), 5);
        Assert.Equal(38.89768, candidates[0].GetProperty("location").GetProperty("y").GetDouble(), 5);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/reverseGeocode")]
    public async Task ReverseGeocode_WithoutAnyLicense_Succeeds()
    {
        using var factory = CreateFactory(devGrantEdition: null);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/services/World/GeocodeServer/reverseGeocode?location=-77.03655,38.89768&f=json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(payload.RootElement.TryGetProperty("address", out var address));
        Assert.Equal("1600 Pennsylvania Ave NW", address.GetProperty("Match_addr").GetString());
        Assert.Equal(-77.03655, payload.RootElement.GetProperty("location").GetProperty("x").GetDouble(), 5);
        Assert.Equal(38.89768, payload.RootElement.GetProperty("location").GetProperty("y").GetDouble(), 5);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer")]
    [SecurityTest]
    public async Task GeocodeServerMetadata_AnonymousCallerWithoutEntitlement_DoesNotAdvertiseBatch()
    {
        var locatorProperties = await GetAnonymousLocatorPropertiesAsync(devGrantEdition: "Community");

        Assert.Equal("false", locatorProperties.GetProperty("SupportsBatch").GetString());
        Assert.False(locatorProperties.TryGetProperty("SuggestedBatchSize", out _));
        Assert.False(locatorProperties.TryGetProperty("MaxBatchSize", out _));
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer")]
    public async Task GeocodeServerMetadata_AnonymousCallerWithEnterprise_AdvertisesBatch()
    {
        var locatorProperties = await GetAnonymousLocatorPropertiesAsync(devGrantEdition: "Enterprise");

        Assert.Equal("true", locatorProperties.GetProperty("SupportsBatch").GetString());
        Assert.Equal(100, locatorProperties.GetProperty("SuggestedBatchSize").GetInt32());
        Assert.True(locatorProperties.TryGetProperty("MaxBatchSize", out _));
    }

    private static async Task<JsonElement> GetAnonymousLocatorPropertiesAsync(string devGrantEdition)
    {
        using var factory = CreateFactory(devGrantEdition);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/rest/services/World/GeocodeServer?f=json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var metadata = payload.RootElement;
        var capabilities = metadata.GetProperty("capabilities").GetString()!.Split(',');
        Assert.Contains("Suggest", capabilities);
        Assert.DoesNotContain("BatchGeocode", capabilities);
        return metadata.GetProperty("locatorProperties").Clone();
    }

    private static HttpRequestMessage CreateGeocodeRequest(string method, string path, string form)
    {
        if (method == "GET")
        {
            return new HttpRequestMessage(HttpMethod.Get, $"{path}?{form}");
        }

        return new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded")
        };
    }

    private static WebApplicationFactory<Program> CreateFactory(
        string? devGrantEdition, FakeGeocodeProvider? provider = null)
    {
        provider ??= new FakeGeocodeProvider(BatchCapableCapabilities);

        return ConfiguredWebApplicationFactory.Create(builder =>
        {
            TestWebApplicationFactory.ConfigureForTests(builder);

            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("Licensing:Mode", "Enabled");
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Geocoding:Enabled"] = "true",
                    ["Geocoding:DefaultProvider"] = provider.Name,
                    ["Geocoding:LocatorName"] = "World",
                    ["Geocoding:DefaultSpatialReferenceWkid"] = "4326"
                });
            });

            // Licensing:DevGrantEdition is read by AddHonuaLicensing while the minimal-hosting-model
            // WebApplicationBuilder is still being configured, before a ConfigureAppConfiguration
            // callback added here would apply. UseSetting (mirrors the
            // IdentityEntitlementGateTests pattern) pushes it in early enough to be honored.
            if (devGrantEdition is not null)
            {
                builder.UseSetting("Licensing:DevGrantEdition", devGrantEdition);
            }

            builder.ConfigureServices(services =>
            {
                services.AddGeocodeProvider(provider.Name, _ => provider, ServiceLifetime.Singleton);
            });
        });
    }

    private sealed class FakeGeocodeProvider(CoreGeocodeProviderCapabilities capabilities) : CoreGeocodeProvider
    {
        public Exception? ReverseFailure { get; init; }

        public bool ReturnNoReverseMatch { get; init; }

        public int BatchCalls { get; private set; }

        public string Name => "fake-gate";

        public CoreGeocodeProviderCapabilities Capabilities => capabilities;

        public Task<IReadOnlyList<CoreGeocodeCandidate>> ForwardGeocodeAsync(CoreForwardGeocodeRequest request, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<CoreGeocodeCandidate>>(
            [
                new CoreGeocodeCandidate(
                    Address: "1600 Pennsylvania Ave NW",
                    X: -77.03655,
                    Y: 38.89768,
                    Score: 99.1,
                    Attributes: new Dictionary<string, string?>(StringComparer.Ordinal) { ["Provider"] = Name },
                    ProviderId: "fake-gate-1")
            ]);

        public Task<CoreReverseGeocodeMatch?> ReverseGeocodeAsync(CoreReverseGeocodeRequest request, CancellationToken cancellationToken)
        {
            if (ReverseFailure is not null)
            {
                return Task.FromException<CoreReverseGeocodeMatch?>(ReverseFailure);
            }

            return Task.FromResult(ReturnNoReverseMatch ? null : new CoreReverseGeocodeMatch(
                Address: "1600 Pennsylvania Ave NW",
                X: request.X,
                Y: request.Y,
                Attributes: new Dictionary<string, string?>(StringComparer.Ordinal) { ["Provider"] = Name },
                ProviderId: "fake-gate-rev-1"));
        }

        public Task<IReadOnlyList<CoreGeocodeSuggestion>> SuggestAsync(CoreSuggestGeocodeRequest request, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<CoreGeocodeSuggestion>>(
                [new CoreGeocodeSuggestion("1600 Pennsylvania Ave NW", "fake-gate-suggest-1", false)]);

        public Task<IReadOnlyList<CoreGeocodeCandidate>> BatchGeocodeAsync(CoreBatchGeocodeRequest request, CancellationToken cancellationToken)
        {
            BatchCalls++;
            var results = new List<CoreGeocodeCandidate>();
            for (var i = 0; i < request.Queries.Count; i++)
            {
                results.Add(new CoreGeocodeCandidate(
                    Address: request.Queries[i],
                    X: -77.03655 + i,
                    Y: 38.89768 + i,
                    Score: 95.0,
                    Attributes: new Dictionary<string, string?>(StringComparer.Ordinal) { ["Provider"] = Name },
                    ProviderId: $"fake-gate-batch-{i}"));
            }

            return Task.FromResult<IReadOnlyList<CoreGeocodeCandidate>>(results);
        }

        public Task<CoreGeocodeProviderHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CoreGeocodeProviderHealth(Name, true));
    }
}

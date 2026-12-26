// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Geocoding.Features.Geocoding;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using CoreBatchGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.BatchGeocodeRequest;
using CoreForwardGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.ForwardGeocodeRequest;
using CoreGeocodeCandidate = Honua.Geocoding.Features.Geocoding.Domain.GeocodeCandidate;
using CoreGeocodeErrorCodes = Honua.Geocoding.Features.Geocoding.Domain.GeocodeErrorCodes;
using CoreGeocodeProvider = Honua.Geocoding.Features.Geocoding.Abstractions.IGeocodeProvider;
using CoreGeocodeProviderCapabilities = Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderCapabilities;
using CoreGeocodeProviderException = Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderException;
using CoreGeocodeProviderHealth = Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderHealth;
using CoreGeocodeRateLimitException = Honua.Geocoding.Features.Geocoding.Domain.GeocodeRateLimitException;
using CoreGeocodeSuggestion = Honua.Geocoding.Features.Geocoding.Domain.GeocodeSuggestion;
using CoreReverseGeocodeMatch = Honua.Geocoding.Features.Geocoding.Domain.ReverseGeocodeMatch;
using CoreReverseGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.ReverseGeocodeRequest;
using CoreSuggestGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.SuggestGeocodeRequest;

namespace Honua.Server.Tests.Features.Geocoding;

[Protocol(TestProtocols.Geocoding)]
public sealed class GeocodingUpstreamErrorTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/findAddressCandidates")]
    public async Task ForwardGeocode_WhenProviderIsRateLimited_Returns429WithoutUpstreamDetail()
    {
        const string secretDetail = "upstream-secret-token=do-not-leak";
        var provider = new ThrowingGeocodeProvider(
            "rate-limited-provider",
            () => new CoreGeocodeRateLimitException($"Rate limit exceeded: {secretDetail}"));
        using var factory = CreateSingleProviderFactory(provider);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/services/World/GeocodeServer/findAddressCandidates?singleLine=test&provider=rate-limited-provider&f=json");

        await response.AssertGeoServicesErrorAsync(429);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Geocoding rate limit exceeded", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretDetail, body, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/findAddressCandidates")]
    public async Task ForwardGeocode_WhenProviderThrowsRateLimitErrorCode_Returns429WithoutUpstreamDetail()
    {
        const string secretDetail = "upstream-secret-token=do-not-leak";
        var provider = new ThrowingGeocodeProvider(
            "rate-limited-code-provider",
            () => new CoreGeocodeProviderException($"Upstream 429: {secretDetail}")
            {
                ProviderName = "rate-limited-code-provider",
                ErrorCode = CoreGeocodeErrorCodes.RateLimitExceeded
            });
        using var factory = CreateSingleProviderFactory(provider);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/services/World/GeocodeServer/findAddressCandidates?singleLine=test&provider=rate-limited-code-provider&f=json");

        await response.AssertGeoServicesErrorAsync(429);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Geocoding rate limit exceeded", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretDetail, body, StringComparison.Ordinal);
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/findAddressCandidates")]
    [InlineData(CoreGeocodeErrorCodes.ServiceUnavailable)]
    [InlineData(CoreGeocodeErrorCodes.NetworkTimeout)]
    public async Task ForwardGeocode_WhenProviderFailsWithUpstreamError_ReturnsSanitized500(string errorCode)
    {
        const string secretDetail = "upstream-secret-body=do-not-leak";
        var provider = new ThrowingGeocodeProvider(
            "upstream-fault-provider",
            () => new CoreGeocodeProviderException($"Upstream failed: {secretDetail}") { ErrorCode = errorCode });
        using var factory = CreateSingleProviderFactory(provider);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/services/World/GeocodeServer/findAddressCandidates?singleLine=test&provider=upstream-fault-provider&f=json");

        await response.AssertGeoServicesErrorAsync(500);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Geocoding service error", body, StringComparison.Ordinal);
        Assert.DoesNotContain(secretDetail, body, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/suggest")]
    public async Task Suggest_WhenNoProviderIsConfigured_ReturnsClientErrorAndOmitsSuggestFromMetadata()
    {
        using var factory = CreateNoProviderFactory();
        using var client = factory.CreateClient();

        using var suggest = await client.GetAsync(
            "/rest/services/World/GeocodeServer/suggest?text=1600&f=json");

        await suggest.AssertGeoServicesErrorAsync(400);
        var suggestBody = await suggest.Content.ReadAsStringAsync();
        Assert.Contains("No configured geocoding provider supports this operation.", suggestBody, StringComparison.Ordinal);

        using var metadata = await client.GetAsync("/rest/services/World/GeocodeServer?f=json");
        await metadata.AssertGeoServicesErrorAsync(400);
        Assert.DoesNotContain("Suggest", await metadata.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    private static WebApplicationFactory<Program> CreateNoProviderFactory()
        => ConfiguredWebApplicationFactory.Create(builder =>
        {
            TestWebApplicationFactory.ConfigureForTests(builder);
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Geocoding:Enabled"] = "true",
                    ["Geocoding:DefaultProvider"] = string.Empty,
                    ["Geocoding:LocatorName"] = "World",
                    ["Geocoding:DefaultSpatialReferenceWkid"] = "4326",
                    ["Geocoding:EnableFailover"] = "false"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICoordinateTransformService>();
                services.AddSingleton(Substitute.For<ICoordinateTransformService>());
            });
        });

    private static WebApplicationFactory<Program> CreateSingleProviderFactory(ThrowingGeocodeProvider provider)
        => ConfiguredWebApplicationFactory.Create(builder =>
        {
            TestWebApplicationFactory.ConfigureForTests(builder);
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Geocoding:Enabled"] = "true",
                    ["Geocoding:DefaultProvider"] = provider.Name,
                    ["Geocoding:LocatorName"] = "World",
                    ["Geocoding:DefaultSpatialReferenceWkid"] = "4326",
                    ["Geocoding:EnableFailover"] = "false"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddGeocodeProvider(provider.Name, _ => provider, ServiceLifetime.Singleton);
                services.RemoveAll<ICoordinateTransformService>();
                services.AddSingleton(Substitute.For<ICoordinateTransformService>());
            });
        });

    private sealed class ThrowingGeocodeProvider(string name, Func<Exception> exceptionFactory) : CoreGeocodeProvider
    {
        private static readonly CoreGeocodeProviderCapabilities FaultCapabilities = new(
            SupportsSuggest: true,
            SupportsBatch: true,
            SupportsStructuredInput: false,
            SupportsBiasing: true);

        public string Name => name;

        public CoreGeocodeProviderCapabilities Capabilities => FaultCapabilities;

        public Task<IReadOnlyList<CoreGeocodeCandidate>> ForwardGeocodeAsync(CoreForwardGeocodeRequest request, CancellationToken cancellationToken)
            => throw exceptionFactory();

        public Task<CoreReverseGeocodeMatch?> ReverseGeocodeAsync(CoreReverseGeocodeRequest request, CancellationToken cancellationToken)
            => throw exceptionFactory();

        public Task<IReadOnlyList<CoreGeocodeSuggestion>> SuggestAsync(CoreSuggestGeocodeRequest request, CancellationToken cancellationToken)
            => throw exceptionFactory();

        public Task<IReadOnlyList<CoreGeocodeCandidate>> BatchGeocodeAsync(CoreBatchGeocodeRequest request, CancellationToken cancellationToken)
            => throw exceptionFactory();

        public Task<CoreGeocodeProviderHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CoreGeocodeProviderHealth(Name, false));
    }
}

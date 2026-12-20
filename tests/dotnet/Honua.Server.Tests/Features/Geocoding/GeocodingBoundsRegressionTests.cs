// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using Honua.Geocoding.Features.Geocoding;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geocoding.Features.Geocoding.Providers;
using Honua.Geocoding.Features.Geocoding.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using CoreBatchGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.BatchGeocodeRequest;
using CoreForwardGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.ForwardGeocodeRequest;
using CoreGeocodeCandidate = Honua.Geocoding.Features.Geocoding.Domain.GeocodeCandidate;
using CoreGeocodeProvider = Honua.Geocoding.Features.Geocoding.Abstractions.IGeocodeProvider;
using CoreGeocodeProviderCapabilities = Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderCapabilities;
using CoreGeocodeProviderHealth = Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderHealth;
using CoreGeocodeSuggestion = Honua.Geocoding.Features.Geocoding.Domain.GeocodeSuggestion;
using CoreReverseGeocodeMatch = Honua.Geocoding.Features.Geocoding.Domain.ReverseGeocodeMatch;
using CoreReverseGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.ReverseGeocodeRequest;
using CoreSuggestGeocodeRequest = Honua.Geocoding.Features.Geocoding.Domain.SuggestGeocodeRequest;

namespace Honua.Server.Tests.Features.Geocoding;

[Protocol(TestProtocols.Geocoding)]
public sealed class GeocodingBoundsRegressionTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    public async Task LocalPostgisSuggest_OversizedText_ThrowsGeocodeRequestException()
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        using var provider = new LocalPostgisGeocodeProvider(
            dataSource,
            new LocalGeocoderProviderConfiguration { Table = "geocode_ref" });
        var request = new CoreSuggestGeocodeRequest(
            Text: new string('a', GeocodeQueryLimits.MaxQueryLength + 1),
            MaxResults: 5);

        await Assert.ThrowsAsync<GeocodeRequestException>(() => provider.SuggestAsync(request));
    }

    [UnitTheory]
    [InlineData(double.NaN, 0, null)]
    [InlineData(double.PositiveInfinity, 0, null)]
    [InlineData(0, double.NegativeInfinity, null)]
    [InlineData(181, 0, null)]
    [InlineData(0, -91, null)]
    [InlineData(0, 0, double.PositiveInfinity)]
    [InlineData(0, 0, double.NaN)]
    public async Task LocalPostgisReverse_InvalidCoordinatesOrRadius_ThrowsGeocodeRequestException(
        double x,
        double y,
        double? distanceMeters)
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        using var provider = new LocalPostgisGeocodeProvider(
            dataSource,
            new LocalGeocoderProviderConfiguration { Table = "geocode_ref" });
        var request = new CoreReverseGeocodeRequest(x, y, DistanceMeters: distanceMeters);

        await Assert.ThrowsAsync<GeocodeRequestException>(() => provider.ReverseGeocodeAsync(request));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{locatorName}/GeocodeServer/findAddressCandidates")]
    public async Task FindAddressCandidates_OversizedNeighborhood_Returns400WithoutCallingProvider()
    {
        var provider = new RecordingGeocodeProvider();
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();
        var neighborhood = new string('n', GeocodeQueryLimits.MaxQueryLength + 1);

        using var response = await client.GetAsync(
            $"/rest/services/World/GeocodeServer/findAddressCandidates?address=1&neighborhood={neighborhood}&f=json");
        await response.AssertGeoServicesErrorAsync(400);

        Assert.Equal(0, provider.ForwardCalls);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{locatorName}/GeocodeServer/geocodeAddresses")]
    public async Task GeocodeAddresses_OverBatchCapWithOversizedTrailingRecord_RejectsOnBatchSize()
    {
        var provider = new RecordingGeocodeProvider();
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();
        var oversized = new string('x', GeocodeQueryLimits.MaxQueryLength + 1);
        var entries = Enumerable.Range(0, 100)
            .Select(i => $"{{\"attributes\":{{\"SingleLine\":\"{i} Main St\"}}}}")
            .Append($"{{\"attributes\":{{\"SingleLine\":\"{oversized}\"}}}}");
        var records = "[" + string.Join(',', entries) + "]";

        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["records"] = records,
            ["f"] = "json",
        });
        using var response = await client.PostAsync(
            "/rest/services/World/GeocodeServer/geocodeAddresses",
            body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("error");
        Assert.Equal(400, error.GetProperty("code").GetInt32());
        var errorText = error.GetProperty("message").GetString() + " " +
            string.Join(' ', error.TryGetProperty("details", out var details)
                ? details.EnumerateArray().Select(static d => d.GetString())
                : []);
        Assert.Contains(GeocodeLimitMetadata.BatchSizeMarker, errorText, StringComparison.Ordinal);
        Assert.Equal(0, provider.BatchCalls);
    }

    private static WebApplicationFactory<Program> CreateFactory(RecordingGeocodeProvider provider)
    {
        return ConfiguredWebApplicationFactory.Create(builder =>
        {
            TestWebApplicationFactory.ConfigureForTests(builder);
            builder.UseSetting("Licensing:DevGrantEdition", "Enterprise");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Geocoding:Enabled"] = "true",
                    ["Geocoding:DefaultProvider"] = provider.Name,
                    ["Geocoding:LocatorName"] = "World",
                    ["Geocoding:DefaultSpatialReferenceWkid"] = "4326",
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddGeocodeProvider(provider.Name, _ => provider, ServiceLifetime.Singleton);
            });
        });
    }

    private sealed class RecordingGeocodeProvider : CoreGeocodeProvider
    {
        public int ForwardCalls { get; private set; }
        public int BatchCalls { get; private set; }

        public string Name => "recording";

        public CoreGeocodeProviderCapabilities Capabilities { get; } = new(
            SupportsForwardGeocode: true,
            SupportsReverseGeocode: true,
            SupportsSuggest: true,
            SupportsBatch: true,
            SupportsStructuredInput: true,
            SupportsBiasing: true)
        {
            MaxBatchSize = 100,
        };

        public Task<IReadOnlyList<CoreGeocodeCandidate>> ForwardGeocodeAsync(
            CoreForwardGeocodeRequest request,
            CancellationToken cancellationToken = default)
        {
            ForwardCalls++;
            return Task.FromResult<IReadOnlyList<CoreGeocodeCandidate>>([]);
        }

        public Task<CoreReverseGeocodeMatch?> ReverseGeocodeAsync(
            CoreReverseGeocodeRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<CoreReverseGeocodeMatch?>(null);

        public Task<IReadOnlyList<CoreGeocodeSuggestion>> SuggestAsync(
            CoreSuggestGeocodeRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CoreGeocodeSuggestion>>([]);

        public Task<IReadOnlyList<CoreGeocodeCandidate>> BatchGeocodeAsync(
            CoreBatchGeocodeRequest request,
            CancellationToken cancellationToken = default)
        {
            BatchCalls++;
            return Task.FromResult<IReadOnlyList<CoreGeocodeCandidate>>([]);
        }

        public Task<CoreGeocodeProviderHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CoreGeocodeProviderHealth(Name, IsHealthy: true));
    }
}

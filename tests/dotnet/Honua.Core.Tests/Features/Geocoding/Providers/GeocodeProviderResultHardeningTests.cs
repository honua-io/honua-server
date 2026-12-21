// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using Amazon.LocationService;
using Amazon.LocationService.Model;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geocoding.Features.Geocoding.Providers;
using NSubstitute;

namespace Honua.Core.Tests.Features.Geocoding.Providers;

public sealed class GeocodeProviderResultHardeningTests
{
    private const double OverflowingRelevance = 1e300;

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ForwardGeocodeAsync_ImportanceThatOverflowsTheScore_ScoresTheMaximum()
    {
        using var httpClient = new HttpClient(new ImportanceStubHandler())
        {
            BaseAddress = new Uri("https://example.com/", UriKind.Absolute)
        };
        var provider = new NominatimGeocodeProvider(
            new NominatimProviderConfiguration
            {
                BaseUrl = "https://example.com",
                UserAgent = "Honua.Tests/1.0",
                TimeoutSeconds = 10,
                MaxResults = 10,
                MaxSuggestions = 5
            },
            httpClient);

        var results = await provider.ForwardGeocodeAsync(
            new ForwardGeocodeRequest("10 Downing St", 5, 4326, null),
            CancellationToken.None);

        Assert.Equal(100d, Assert.Single(results).Score);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ForwardGeocodeAsync_PlaceWithOneOrdinate_ReturnsTheCandidateWithoutCoordinates()
    {
        var client = Substitute.For<IAmazonLocationService>();
        client.SearchPlaceIndexForTextAsync(Arg.Any<SearchPlaceIndexForTextRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SearchPlaceIndexForTextResponse
            {
                Results =
                [
                    new SearchForTextResult
                    {
                        PlaceId = "place-1",
                        Relevance = OverflowingRelevance,
                        Place = new Place { Label = "One ordinate", Geometry = new PlaceGeometry { Point = [12.5] } }
                    }
                ]
            });
        using var provider = new AmazonLocationGeocodeProvider(
            new AmazonLocationProviderConfiguration { Enabled = true, PlaceIndexName = "index-1" },
            client);

        var results = await provider.ForwardGeocodeAsync(
            new ForwardGeocodeRequest("one ordinate", 5, 4326, null),
            CancellationToken.None);

        var candidate = Assert.Single(results);
        Assert.Equal((0d, 0d), (candidate.X, candidate.Y));
        Assert.Equal(100d, candidate.Score);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0)]
    [InlineData(4_294_968)]
    public void Validate_ProviderTimeoutOutsideTheCancellationRange_Fails(int timeoutSeconds)
    {
        var configuration = new GeocodingConfiguration();
        configuration.Providers.AmazonLocation = new AmazonLocationProviderConfiguration
        {
            Enabled = true,
            PlaceIndexName = "index-1",
            TimeoutSeconds = timeoutSeconds
        };

        var result = new GeocodingConfigurationValidator().Validate(null, configuration);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? [], failure => failure.Contains("TimeoutSeconds", StringComparison.Ordinal));
    }

    private sealed class ImportanceStubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "[{\"place_id\":101,\"display_name\":\"10 Downing St, London\",\"lat\":\"51.5034\",\"lon\":\"-0.1276\",\"importance\":1e300}]",
                    Encoding.UTF8,
                    "application/json")
            });
    }
}

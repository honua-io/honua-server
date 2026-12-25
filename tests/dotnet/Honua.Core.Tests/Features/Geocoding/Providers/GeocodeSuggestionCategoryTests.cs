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

// A chosen suggestion is searched again with its category as a filter, so the category must be one the candidate reports.
public sealed class GeocodeSuggestionCategoryTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("AddressType", "PointAddress")]
    [InlineData("StreetType", "StreetAddress")]
    [InlineData("IntersectionType", "StreetAddress")]
    [InlineData("NeighborhoodType", "Neighborhood")]
    [InlineData("MunicipalityType", "City")]
    [InlineData("SubRegionType", "County")]
    [InlineData("RegionType", "State")]
    [InlineData("CountryType", "Country")]
    [InlineData("PostalCodeType", "PostalCode")]
    [InlineData("PointOfInterestType", "Locality")]
    public async Task AmazonLocation_ChosenSuggestion_KeepsItsCandidate(string category, string addressType)
    {
        var client = Substitute.For<IAmazonLocationService>();
        client.SearchPlaceIndexForSuggestionsAsync(Arg.Any<SearchPlaceIndexForSuggestionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SearchPlaceIndexForSuggestionsResponse
            {
                Results = [new SearchForSuggestionsResult { PlaceId = "place-1", Text = "Main", Categories = [category] }],
            });
        client.SearchPlaceIndexForTextAsync(Arg.Any<SearchPlaceIndexForTextRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SearchPlaceIndexForTextResponse
            {
                Results =
                [
                    new SearchForTextResult
                    {
                        PlaceId = "place-1",
                        Relevance = 1,
                        Place = new Place { Label = "Main", Categories = [category], Geometry = new PlaceGeometry { Point = [1, 2] } },
                    },
                ],
            });
        using var provider = AmazonLocation(client);

        var suggestion = Assert.Single(await provider.SuggestAsync(new SuggestGeocodeRequest("Main", 5, null), CancellationToken.None));
        var candidate = Assert.Single(await provider.ForwardGeocodeAsync(
            new ForwardGeocodeRequest("Main", 5, 4326, null), CancellationToken.None));

        Assert.Equal(addressType, candidate.AddressType);
        AssertCategoryKeeps(suggestion, candidate);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(5, 5)]
    [InlineData(50, 15)]
    public async Task AmazonLocation_SuggestionCount_StaysWithinTheServiceLimit(int requested, int sent)
    {
        var client = Substitute.For<IAmazonLocationService>();
        client.SearchPlaceIndexForSuggestionsAsync(Arg.Any<SearchPlaceIndexForSuggestionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SearchPlaceIndexForSuggestionsResponse { Results = [] });
        using var provider = AmazonLocation(client);

        await provider.SuggestAsync(new SuggestGeocodeRequest("Main", requested, null), CancellationToken.None);

        await client.Received(1).SearchPlaceIndexForSuggestionsAsync(
            Arg.Is<SearchPlaceIndexForSuggestionsRequest>(request => request.MaxResults == sent), Arg.Any<CancellationToken>());
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("Point Address", null)]
    [InlineData("Street", null)]
    [InlineData("Geography", "Municipality")]
    [InlineData("Geography", "CountryRegion")]
    [InlineData("POI", null)]
    public async Task AzureMaps_ChosenSuggestion_KeepsItsCandidate(string type, string? entityType)
    {
        var entity = entityType is null ? "null" : $"\"{entityType}\"";
        var body = $$$"""
            {"results":[{"type":"{{{type}}}","entityType":{{{entity}}},"id":"place-1","score":1,"address":{"freeformAddress":"Main"},"position":{"lat":1,"lon":2}}]}
            """;
        using var httpClient = new HttpClient(new ErrorStatusHttpMessageHandler(HttpStatusCode.OK, body))
        {
            BaseAddress = new Uri("https://example.com/", UriKind.Absolute),
        };
        var provider = new AzureMapsGeocodeProvider(
            new AzureMapsProviderConfiguration
            {
                BaseUrl = "https://example.com",
                SubscriptionKey = "test-key",
                TimeoutSeconds = 10,
                ApiVersion = "1.0",
                MaxResults = 10,
            },
            httpClient);

        var suggestion = Assert.Single(await provider.SuggestAsync(new SuggestGeocodeRequest("Main", 5, null), CancellationToken.None));
        var candidate = Assert.Single(await provider.ForwardGeocodeAsync(
            new ForwardGeocodeRequest("Main", 5, 4326, null), CancellationToken.None));

        AssertCategoryKeeps(suggestion, candidate);
    }

    private static AmazonLocationGeocodeProvider AmazonLocation(IAmazonLocationService client)
        => new(
            new AmazonLocationProviderConfiguration { Enabled = true, PlaceIndexName = "index-1", MaxResults = 50 },
            client);

    private static void AssertCategoryKeeps(GeocodeSuggestion suggestion, GeocodeCandidate candidate)
        => Assert.True(
            GeocodeCategoryFilter.Matches(candidate.AddressType, GeocodeCategoryFilter.ParseCategories(suggestion.Category)),
            $"'{suggestion.Category}' drops a candidate of type '{candidate.AddressType}'.");
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.RegularExpressions;
using Amazon.LocationService.Model;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geocoding.Features.Geocoding.Providers;
using Honua.Geocoding.Features.Geocoding.ReferenceDataImport;

namespace Honua.Core.Tests.Features.Geocoding;

public sealed class AuditWave21GeocodingHardeningTests
{
    private const int MaxTimeoutSeconds = 4_294_967;

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(MaxTimeoutSeconds + 1)]
    public void GeocodingConfigurationValidator_InvalidAzureAndAmazonTimeout_ReturnsErrors(int timeoutSeconds)
    {
        var config = new GeocodingConfiguration
        {
            Providers = new ProvidersConfiguration
            {
                AzureMaps = new AzureMapsProviderConfiguration
                {
                    Enabled = true,
                    SubscriptionKey = "test-key",
                    BaseUrl = "https://atlas.microsoft.com",
                    ApiVersion = "1.0",
                    TimeoutSeconds = timeoutSeconds
                },
                AmazonLocation = new AmazonLocationProviderConfiguration
                {
                    Enabled = true,
                    Region = "us-east-1",
                    PlaceIndexName = "test-index",
                    UseIamRole = true,
                    TimeoutSeconds = timeoutSeconds
                },
                Nominatim = new NominatimProviderConfiguration
                {
                    Enabled = true,
                    BaseUrl = "https://nominatim.openstreetmap.org",
                    UserAgent = "HonuaTest/1.0",
                    TimeoutSeconds = timeoutSeconds
                }
            }
        };

        var validator = new GeocodingConfigurationValidator();
        var result = validator.Validate(null, config);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("AzureMaps:TimeoutSeconds", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("AmazonLocation:TimeoutSeconds", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("Nominatim:TimeoutSeconds", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void LocatorNameRegex_TrailingNewline_IsRejected()
    {
        var method = typeof(GeocoderReferenceDataImportService).GetMethod(
            "LocatorNameRegex",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var regex = (Regex)method!.Invoke(null, null)!;
        Assert.DoesNotMatch(regex, "World\n");
        Assert.Matches(regex, "World");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void AmazonLocationGeocodeProvider_ConvertSearchResults_ShortPointDoesNotThrow()
    {
        var config = new AmazonLocationProviderConfiguration
        {
            PlaceIndexName = "test-index",
            UseIamRole = true
        };
        using var provider = new AmazonLocationGeocodeProvider(config, new UnusedLocationClient());
        var method = typeof(AmazonLocationGeocodeProvider).GetMethod(
            "ConvertSearchResults",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var results = new List<SearchForTextResult>
        {
            CreateResult("short-point", [10.0]),
            CreateResult("empty-point", [])
        };

        var request = new ForwardGeocodeRequest("Short Point");
        var candidates = (List<GeocodeCandidate>)method!.Invoke(provider, [results, request])!;

        Assert.Equal(2, candidates.Count);
        Assert.Equal(0, candidates[0].X);
        Assert.Equal(0, candidates[0].Y);
        Assert.Equal(0, candidates[1].X);
        Assert.Equal(0, candidates[1].Y);
    }

    private static SearchForTextResult CreateResult(string id, List<double> point)
        => new()
        {
            PlaceId = id,
            Relevance = 0.9,
            Place = new Place { Label = id, Geometry = new PlaceGeometry { Point = point } }
        };

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void ProviderCalculateSearchScore_NonFiniteFactor_ReturnsDeterministicScore(double factor)
    {
        var amazonScore = InvokeAmazonScore(factor);
        var azureScore = InvokeAzureScore(factor);
        var nominatimScore = InvokeNominatimScore(factor);

        Assert.Equal(100, amazonScore);
        Assert.Equal(100, azureScore);
        Assert.Equal(100, nominatimScore);
    }

    private static double InvokeAmazonScore(double relevance)
    {
        var method = typeof(AmazonLocationGeocodeProvider).GetMethod(
            "CalculateSearchScore",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (double)method!.Invoke(null, [new SearchForTextResult { Relevance = relevance }, 0])!;
    }

    private static double InvokeAzureScore(double score)
    {
        var method = typeof(AzureMapsGeocodeProvider).GetMethod(
            "CalculateSearchScore",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = new AzureMapsGeocodeProvider.AzureMapsSearchResult { Score = score };
        return (double)method!.Invoke(null, [result, 0])!;
    }

    private static double InvokeNominatimScore(double importance)
    {
        var method = typeof(NominatimGeocodeProvider).GetMethod(
            "CalculateSearchScore",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = new NominatimGeocodeProvider.NominatimSearchResult { Importance = importance };
        return (double)method!.Invoke(null, [result, 0])!;
    }

    private sealed class UnusedLocationClient : Amazon.LocationService.AmazonLocationServiceClient
    {
        public UnusedLocationClient()
            : base(new Amazon.Runtime.BasicAWSCredentials("ak", "sk"), Amazon.RegionEndpoint.USEast1)
        {
        }
    }
}

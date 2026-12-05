// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Server.Features.Geocoding;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Geocoding;

public sealed class GeocodingOptionsValidatorTests
{
    private readonly GeocodingOptionsValidator _validator = new();

    [UnitTest]
    public void Defaults_LeaveNominatimOptInAndValidateWithoutDefaultProvider()
    {
        var options = new GeocodingOptions();
        var canonical = new GeocodingConfiguration();

        Assert.Equal(string.Empty, options.DefaultProvider);
        Assert.Equal(string.Empty, canonical.DefaultProvider);
        Assert.False(canonical.Providers.Nominatim.Enabled);
        Assert.True(_validator.Validate(null, options).Succeeded);
        Assert.True(new GeocodingConfigurationValidator().Validate(null, canonical).Succeeded);
    }

    [UnitTest]
    public void Validate_WithPublicHttpsBaseUrl_ReturnsSuccess()
    {
        // Literal public IP avoids depending on DNS in the unit-test process.
        // OutboundHttpUrlValidatorTests cover the DNS resolution path independently.
        var options = CreateOptions("https://8.8.8.8/nominatim");

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded);
    }

    [UnitTest]
    public void Validate_WithInsecureBaseUrl_ReturnsFailure()
    {
        var options = CreateOptions("http://nominatim.example");

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("BaseUrl") &&
            failure.Contains("HTTPS", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_WithPrivateBaseUrl_ReturnsFailure()
    {
        var options = CreateOptions("https://127.0.0.1:8080");

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("BaseUrl") &&
            failure.Contains("private", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTheory]
    [InlineData("City/Street")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("City\nStreet")]
    public void Validate_WithUnsafeLocatorName_ReturnsFailure(string locatorName)
    {
        var options = CreateOptions("https://8.8.8.8/nominatim");
        options.LocatorName = locatorName;

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("LocatorName"));
    }

    [UnitTheory]
    [InlineData("München")]
    [InlineData("City%2FStreet")]
    [InlineData("City\\Street")]
    [InlineData("City.Street")]
    public void Validate_WithRouteSafeUnicodeAndLiteralPercentName_ReturnsSuccess(string locatorName)
    {
        var options = CreateOptions("https://8.8.8.8/nominatim");
        options.LocatorName = locatorName;

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded);
    }

    private static GeocodingOptions CreateOptions(string baseUrl)
        => new()
        {
            LocatorName = "World",
            DefaultProvider = "nominatim",
            DefaultSpatialReferenceWkid = 4326,
            Nominatim = new NominatimGeocodingOptions
            {
                BaseUrl = baseUrl,
                UserAgent = "Honua.Tests/1.0",
                TimeoutSeconds = 10,
                DefaultMaxResults = 10,
                DefaultMaxSuggestions = 5
            }
        };
}

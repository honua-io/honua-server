// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Amazon;
using Amazon.LocationService;
using Amazon.LocationService.Model;
using Amazon.Runtime;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;

namespace Honua.Geocoding.Features.Geocoding.Providers;

internal sealed class AmazonLocationGeocodeProvider : BaseGeocodeProvider, IDisposable
{
    public const string ProviderName = "amazon-location";

    private const int MaxSuggestionsPerRequest = 15;

    private readonly AmazonLocationProviderConfiguration _configuration;
    private readonly IAmazonLocationService _locationClient;
    private readonly bool _disposeClient;

    public AmazonLocationGeocodeProvider(
        AmazonLocationProviderConfiguration configuration,
        IAmazonLocationService? locationClient = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));

        if (string.IsNullOrWhiteSpace(configuration.PlaceIndexName))
        {
            throw new GeocodeProviderException("Amazon Location place index name is required")
            {
                ProviderName = ProviderName,
                ErrorCode = GeocodeErrorCodes.InvalidConfiguration
            };
        }

        if (locationClient != null)
        {
            _locationClient = locationClient;
            _disposeClient = false;
        }
        else
        {
            _locationClient = CreateLocationClient(configuration);
            _disposeClient = true;
        }
    }

    public override string Name => ProviderName;

    public override GeocodeProviderCapabilities Capabilities => new(
        SupportsForwardGeocode: true,
        SupportsReverseGeocode: true,
        SupportsSuggest: true,
        SupportsBatch: false, // AWS Location Service doesn't have native batch support
        SupportsStructuredInput: true, // Mapped: AWS Location v1 has no structured fields, so structured components are composed into the Text query
        SupportsBiasing: true)
    {
        SupportedSpatialReferences = [4326], // AWS Location returns WGS84 coordinates
        SupportedStructuredFields = GeocodeStructuredFields.All(),
        MaxResultsPerRequest = 50,
        MaxBatchSize = 0,
        RequiresAuthentication = true,
        SupportedLanguages = ["en", "ar", "cs", "da", "de", "en", "es", "fi", "fr", "he", "hu", "it", "ja", "ko", "nb", "nl", "pl", "pt", "ru", "sv", "th", "tr", "zh"],
        DefaultTimeoutSeconds = _configuration.TimeoutSeconds,
        RateLimitPerMinute = 100 // AWS Location Service default limit
    };

    public override async Task<IReadOnlyList<GeocodeCandidate>> ForwardGeocodeAsync(
        ForwardGeocodeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return [];
        }

        if (!ValidateSpatialReference(request.SpatialReferenceWkid))
        {
            throw new GeocodeRequestException($"Unsupported spatial reference: {request.SpatialReferenceWkid}")
            {
                ParameterName = nameof(request.SpatialReferenceWkid)
            };
        }

        try
        {
            // AWS Location v1 SearchPlaceIndexForText accepts only a single Text field, so structured
            // components are composed into a normalized, comma-delimited query (graceful mapping)
            // rather than dropped or producing a malformed request.
            var searchText = ComposeStructuredText(request.StructuredAddress) ?? request.Query;

            var searchRequest = new SearchPlaceIndexForTextRequest
            {
                IndexName = _configuration.PlaceIndexName,
                Text = searchText,
                MaxResults = ValidateMaxResults(request.MaxResults)
            };

            // Add country filter if provided
            if (BuildFilterCountries(request.CountryCodes) is { Count: > 0 } filterCountries)
            {
                searchRequest.FilterCountries = filterCountries;
            }

            // Add a bias position. An explicit proximity-bias location wins; otherwise fall back
            // to the centre of the search bounds. Amazon Location weights nearby results higher
            // when BiasPosition is supplied.
            if (request.BiasLocation != null)
            {
                searchRequest.BiasPosition = [request.BiasLocation.X, request.BiasLocation.Y];
            }
            else if (request.SearchBounds != null)
            {
                var centerX = (request.SearchBounds.XMin + request.SearchBounds.XMax) / 2;
                var centerY = (request.SearchBounds.YMin + request.SearchBounds.YMax) / 2;
                searchRequest.BiasPosition = [centerX, centerY];
            }

            var response = await _locationClient.SearchPlaceIndexForTextAsync(searchRequest, cancellationToken).ConfigureAwait(false);

            return ConvertSearchResults(response.Results, request);
        }
        catch (Amazon.LocationService.Model.ResourceNotFoundException ex)
        {
            throw new GeocodeProviderException($"Amazon Location place index '{_configuration.PlaceIndexName}' not found: {ex.Message}", ex)
            {
                ProviderName = Name,
                ErrorCode = GeocodeErrorCodes.InvalidConfiguration
            };
        }
        catch (Amazon.LocationService.Model.ThrottlingException ex)
        {
            throw new GeocodeRateLimitException($"Amazon Location rate limit exceeded: {ex.Message}", ex)
            {
                ProviderName = Name,
                RetryAfter = TimeSpan.FromSeconds(60) // Default retry after 60 seconds
            };
        }
        catch (Amazon.LocationService.Model.AccessDeniedException ex)
        {
            throw new GeocodeAuthenticationException($"Amazon Location access denied: {ex.Message}", ex)
            {
                ProviderName = Name
            };
        }
        catch (AmazonServiceException ex)
        {
            throw new GeocodeProviderException($"Amazon Location service error: {ex.Message}", ex)
            {
                ProviderName = Name,
                ErrorCode = GeocodeErrorCodes.ServiceUnavailable
            };
        }
    }

    public override async Task<ReverseGeocodeMatch?> ReverseGeocodeAsync(
        ReverseGeocodeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!ValidateSpatialReference(request.SpatialReferenceWkid))
        {
            throw new GeocodeRequestException($"Unsupported spatial reference: {request.SpatialReferenceWkid}")
            {
                ParameterName = nameof(request.SpatialReferenceWkid)
            };
        }

        try
        {
            var reverseRequest = new SearchPlaceIndexForPositionRequest
            {
                IndexName = _configuration.PlaceIndexName,
                Position = [request.X, request.Y],
                MaxResults = 1
            };

            // Add language preference if provided
            if (!string.IsNullOrWhiteSpace(request.LanguageCode))
            {
                reverseRequest.Language = request.LanguageCode;
            }

            var response = await _locationClient.SearchPlaceIndexForPositionAsync(reverseRequest, cancellationToken).ConfigureAwait(false);

            return ConvertReverseResult(response.Results.FirstOrDefault(), request);
        }
        catch (Amazon.LocationService.Model.ResourceNotFoundException ex)
        {
            throw new GeocodeProviderException($"Amazon Location place index '{_configuration.PlaceIndexName}' not found: {ex.Message}", ex)
            {
                ProviderName = Name,
                ErrorCode = GeocodeErrorCodes.InvalidConfiguration
            };
        }
        catch (Amazon.LocationService.Model.ThrottlingException ex)
        {
            throw new GeocodeRateLimitException($"Amazon Location rate limit exceeded: {ex.Message}", ex)
            {
                ProviderName = Name,
                RetryAfter = TimeSpan.FromSeconds(60) // Default retry after 60 seconds
            };
        }
        catch (Amazon.LocationService.Model.AccessDeniedException ex)
        {
            throw new GeocodeAuthenticationException($"Amazon Location access denied: {ex.Message}", ex)
            {
                ProviderName = Name
            };
        }
        catch (AmazonServiceException ex)
        {
            throw new GeocodeProviderException($"Amazon Location service error: {ex.Message}", ex)
            {
                ProviderName = Name,
                ErrorCode = GeocodeErrorCodes.ServiceUnavailable
            };
        }
    }

    protected override async Task<IReadOnlyList<GeocodeSuggestion>> SuggestCoreAsync(
        SuggestGeocodeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return [];
        }

        try
        {
            var suggestRequest = new SearchPlaceIndexForSuggestionsRequest
            {
                IndexName = _configuration.PlaceIndexName,
                Text = request.Text,
                MaxResults = Math.Min(ValidateMaxResults(request.MaxResults), MaxSuggestionsPerRequest)
            };

            // Add country filter if provided
            if (BuildFilterCountries(request.CountryCodes) is { Count: > 0 } suggestFilterCountries)
            {
                suggestRequest.FilterCountries = suggestFilterCountries;
            }

            // Add bias position if provided
            if (request.BiasLocation != null)
            {
                suggestRequest.BiasPosition = [request.BiasLocation.X, request.BiasLocation.Y];
            }

            var response = await _locationClient.SearchPlaceIndexForSuggestionsAsync(suggestRequest, cancellationToken).ConfigureAwait(false);

            return ConvertSuggestionResults(response.Results);
        }
        catch (Amazon.LocationService.Model.ResourceNotFoundException ex)
        {
            throw new GeocodeProviderException($"Amazon Location place index '{_configuration.PlaceIndexName}' not found: {ex.Message}", ex)
            {
                ProviderName = Name,
                ErrorCode = GeocodeErrorCodes.InvalidConfiguration
            };
        }
        catch (Amazon.LocationService.Model.ThrottlingException ex)
        {
            throw new GeocodeRateLimitException($"Amazon Location rate limit exceeded: {ex.Message}", ex)
            {
                ProviderName = Name,
                RetryAfter = TimeSpan.FromSeconds(60) // Default retry after 60 seconds
            };
        }
        catch (Amazon.LocationService.Model.AccessDeniedException ex)
        {
            throw new GeocodeAuthenticationException($"Amazon Location access denied: {ex.Message}", ex)
            {
                ProviderName = Name
            };
        }
        catch (AmazonServiceException ex)
        {
            throw new GeocodeProviderException($"Amazon Location service error: {ex.Message}", ex)
            {
                ProviderName = Name,
                ErrorCode = GeocodeErrorCodes.ServiceUnavailable
            };
        }
    }

    protected override async Task CheckHealthCoreAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var request = new DescribePlaceIndexRequest
            {
                IndexName = _configuration.PlaceIndexName
            };

            await _locationClient.DescribePlaceIndexAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Amazon.LocationService.Model.ResourceNotFoundException ex)
        {
            throw new GeocodeProviderException($"Amazon Location place index '{_configuration.PlaceIndexName}' not found: {ex.Message}", ex)
            {
                ProviderName = Name,
                ErrorCode = GeocodeErrorCodes.InvalidConfiguration
            };
        }
        catch (Amazon.LocationService.Model.AccessDeniedException ex)
        {
            throw new GeocodeAuthenticationException($"Amazon Location access denied: {ex.Message}", ex)
            {
                ProviderName = Name
            };
        }
        catch (AmazonServiceException ex)
        {
            throw new GeocodeProviderException($"Amazon Location service error: {ex.Message}", ex)
            {
                ProviderName = Name,
                ErrorCode = GeocodeErrorCodes.ServiceUnavailable
            };
        }
    }

    public void Dispose()
    {
        if (_disposeClient)
        {
            _locationClient?.Dispose();
        }
    }

    // Composes the canonical structured-address components into a single comma-delimited query in a
    // stable field order. Returns null when no structured component is present, so the caller falls
    // back to the flattened single-line query.
    internal static string? ComposeStructuredText(StructuredAddress? structured)
    {
        if (structured is null)
        {
            return null;
        }

        var streetLine = string.Join(' ', new[] { structured.AddressNumber, structured.StreetName }
            .Where(static p => !string.IsNullOrWhiteSpace(p)));

        var parts = new[]
        {
            streetLine,
            structured.Neighborhood,
            structured.City,
            structured.Region,
            structured.PostalCode,
            structured.Country
        }
        .Where(static p => !string.IsNullOrWhiteSpace(p))
        .Select(static p => p!.Trim());

        var composed = string.Join(", ", parts);
        return string.IsNullOrWhiteSpace(composed) ? null : composed;
    }

    private static AmazonLocationServiceClient CreateLocationClient(AmazonLocationProviderConfiguration configuration)
    {
        var regionEndpoint = RegionEndpoint.GetBySystemName(configuration.Region);

        if (!configuration.UseIamRole)
        {
            // Use explicit credentials
            if (string.IsNullOrWhiteSpace(configuration.AccessKeyId) || string.IsNullOrWhiteSpace(configuration.SecretAccessKey))
            {
                throw new GeocodeProviderException("Amazon Location Service access keys are required when not using IAM role")
                {
                    ProviderName = ProviderName,
                    ErrorCode = GeocodeErrorCodes.InvalidConfiguration
                };
            }

            var credentials = new BasicAWSCredentials(configuration.AccessKeyId, configuration.SecretAccessKey);
            return new AmazonLocationServiceClient(credentials, regionEndpoint);
        }

        // Use IAM role or default credential chain
        return new AmazonLocationServiceClient(regionEndpoint);
    }

    private List<GeocodeCandidate> ConvertSearchResults(
        List<SearchForTextResult> results,
        ForwardGeocodeRequest request)
    {
        var candidates = new List<GeocodeCandidate>();

        for (int i = 0; i < results.Count; i++)
        {
            var result = results[i];

            var attributes = BuildAttributes(
                providerId: result.PlaceId,
                additionalAttributes: new Dictionary<string, string?>
                {
                    ["relevance"] = result.Relevance is double relevance ? relevance.ToString(CultureInfo.InvariantCulture) : null,
                    ["distance"] = result.Distance is double distance ? distance.ToString(CultureInfo.InvariantCulture) : null,
                    ["interpolated"] = result.Place?.Interpolated?.ToString().ToLowerInvariant() ?? "false"
                });

            var score = CalculateSearchScore(result, i);
            var (x, y) = ReadPoint(result.Place?.Geometry?.Point);

            candidates.Add(new GeocodeCandidate(
                Address: result.Place?.Label ?? "Unknown Address",
                X: x,
                Y: y,
                Score: score,
                Attributes: attributes,
                ProviderId: result.PlaceId,
                DistanceMeters: result.Distance)
            {
                MatchLevel = result.Place?.Interpolated == true ? "interpolated" : "exact",
                AddressType = GetAddressType(result.Place?.Categories) ?? UnclassifiedAddressType,
                SpatialReferenceWkid = request.SpatialReferenceWkid,
                StructuredAddress = ConvertPlace(result.Place)
            });
        }

        return candidates;
    }

    private static (double X, double Y) ReadPoint(List<double>? point)
        => point is { Count: >= 2 } ? (point[0], point[1]) : (0, 0);

    private ReverseGeocodeMatch? ConvertReverseResult(
        SearchForPositionResult? result,
        ReverseGeocodeRequest request)
    {
        if (result?.Place == null)
        {
            return null;
        }

        var attributes = BuildAttributes(
                providerId: result.PlaceId,
                additionalAttributes: new Dictionary<string, string?>
                {
                    ["distance"] = result.Distance is double distance ? distance.ToString(CultureInfo.InvariantCulture) : null,
                    ["interpolated"] = result.Place.Interpolated?.ToString().ToLowerInvariant() ?? "false"
                });

        var structuredAddress = ConvertPlace(result.Place);

        return new ReverseGeocodeMatch(
            Address: result.Place.Label ?? "Unknown Address",
            X: request.X,
            Y: request.Y,
            Attributes: attributes,
            ProviderId: result.PlaceId,
            DistanceMeters: result.Distance)
        {
            AddressType = GetAddressType(result.Place.Categories) ?? UnclassifiedAddressType,
            SpatialReferenceWkid = request.SpatialReferenceWkid,
            StructuredAddress = structuredAddress
        };
    }

    private static List<GeocodeSuggestion> ConvertSuggestionResults(List<SearchForSuggestionsResult> results)
    {
        var suggestions = new List<GeocodeSuggestion>();

        for (int i = 0; i < results.Count; i++)
        {
            var result = results[i];

            suggestions.Add(new GeocodeSuggestion(
                Text: result.Text,
                MagicKey: result.PlaceId ?? $"aws_suggestion_{i}",
                IsCollection: false)
            {
                Category = GetAddressType(result.Categories)
            });
        }

        return suggestions;
    }

    private static double CalculateSearchScore(SearchForTextResult result, int resultIndex)
    {
        // Start with base score that decreases with position
        var baseScore = Math.Max(100 - (resultIndex * 5), 20);

        return GeocodeSearchScore.Scale(baseScore, result.Relevance ?? 1.0);
    }

    private static string? GetAddressType(List<string>? categories)
        => categories?.FirstOrDefault() switch
        {
            "AddressType" => "PointAddress",
            "StreetType" => "StreetAddress",
            "IntersectionType" => "StreetAddress",
            "NeighborhoodType" => "Neighborhood",
            "MunicipalityType" => "City",
            "SubRegionType" => "County",
            "RegionType" => "State",
            "CountryType" => "Country",
            "PostalCodeType" => "PostalCode",
            _ => null
        };

    internal static List<string>? BuildFilterCountries(string? countryCodes)
    {
        if (string.IsNullOrWhiteSpace(countryCodes))
        {
            return null;
        }

        var codes = new List<string>();
        foreach (var raw in countryCodes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var alpha3 = GeocodeCountryCodes.ToIsoAlpha3(raw)
                ?? throw new GeocodeRequestException($"Unsupported country code '{raw}' for Amazon Location filtering.")
                {
                    ParameterName = nameof(ForwardGeocodeRequest.CountryCodes)
                };
            if (!codes.Contains(alpha3, StringComparer.Ordinal))
            {
                codes.Add(alpha3);
            }
        }

        return codes;
    }

    private static StructuredAddress? ConvertPlace(Place? place)
    {
        if (place == null) return null;

        return new StructuredAddress
        {
            AddressNumber = place.AddressNumber,
            StreetName = place.Street,
            City = place.Municipality,
            Region = place.Region,
            PostalCode = place.PostalCode,
            Country = place.Country,
            Neighborhood = place.Neighborhood,
            Subaddress = place.SubRegion
        };
    }
}

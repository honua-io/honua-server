// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geocoding.Features.Geocoding.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.GeocodeServer;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Features.Geocoding;

internal sealed class GeocodingHandler(
    IGeocodeCoordinatorService coordinatorService,
    IGeocodeProviderRegistry providerRegistry,
    IOptions<GeocodingOptions> options,
    ILogger<GeocodingLogCategory> logger)
{
    private const string JsonFormat = "json";
    private const string PrettyJsonFormat = "pjson";
    private const string JsonContentType = "application/json";

    private const int GeocodeDefaultLocationWkid = 4326;

    private readonly IGeocodeCoordinatorService _coordinatorService = coordinatorService ?? throw new ArgumentNullException(nameof(coordinatorService));
    private readonly IGeocodeProviderRegistry _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
    private readonly GeocodingOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    private readonly ILogger<GeocodingLogCategory> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<IResult> HandleMetadataAsync(HttpContext context, string? locatorName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var locatorValidation = ValidateLocatorName(context, locatorName);
        if (locatorValidation != null)
        {
            return locatorValidation;
        }

        var (values, readError) = await TryReadGeocodeRequestValuesAsync(context, cancellationToken).ConfigureAwait(false);
        if (values is null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        if (!IsSupportedFormat(GetValue(values, "f")))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");
        }

        try
        {
            var requestedProviderName = GetValue(values, "provider");
            var providerName = ResolveProviderName(requestedProviderName);
            var provider = TryGetProvider(providerName);
            if (provider == null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Geocoding provider not found or not configured.");
            }

            var capabilities = GeocodeServerCapabilities.ApplyLicense(
                provider.Capabilities, context.RequestServices.GetRequiredService<ILicenseEntitlementService>());

            var response = new GeocodeServerInfoResponse
            {
                ServiceDescription = "Honua GeocodeServer",
                Capabilities = GeocodeServerCapabilities.Format(capabilities),
                SpatialReference = new GeocodeSpatialReference
                {
                    Wkid = _options.DefaultSpatialReferenceWkid,
                    LatestWkid = _options.DefaultSpatialReferenceWkid
                },
                LocatorProperties = BuildLocatorProperties(provider.Name, capabilities)
            };

            return Results.Json(response, GeocodingJsonContext.Default.GeocodeServerInfoResponse, contentType: JsonContentType);
        }
        // Intentional broad catch: this is the request-handling boundary for the GeocodeServer
        // metadata endpoint; the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            GeocodingLog.OperationFailed(_logger, "metadata", "unknown", ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "Unable to resolve geocoding provider configuration.");
        }
    }

    public async Task<IResult> HandleFindAddressCandidatesAsync(HttpContext context, string? locatorName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var locatorValidation = ValidateLocatorName(context, locatorName);
        if (locatorValidation != null)
        {
            return locatorValidation;
        }

        var (values, readError) = await TryReadGeocodeRequestValuesAsync(context, cancellationToken).ConfigureAwait(false);
        if (values is null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        if (!IsSupportedFormat(GetValue(values, "f")))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");
        }

        // A magicKey (issued by a prior suggest) deterministically identifies the suggestion the
        // caller picked: it carries the resolvable text, the originating provider, and the category.
        // When supplied, it resolves that suggestion directly rather than treating free text as the
        // query. An opaque-but-unverifiable token is rejected (it was not minted by this service).
        var rawMagicKey = GetValue(values, "magicKey");
        GeocodeMagicKey? decodedMagicKey = null;
        if (!string.IsNullOrWhiteSpace(rawMagicKey) &&
            (!GeocodeMagicKeyCodec.TryDecode(rawMagicKey, out decodedMagicKey) || decodedMagicKey is null))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "magicKey is invalid or was not issued by this service.");
        }

        // magicKey carries the resolvable suggestion text; fall back to singleLine/structured input.
        var query = decodedMagicKey?.Text ?? BuildForwardQuery(values);
        if (string.IsNullOrWhiteSpace(query))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "singleLine is required, or provide structured fields: address, city, region, postal, countryCode.");
        }

        try
        {
            // Cap length and distinct tokens before any provider builds a predicate per token.
            GeocodeQueryLimits.EnsureBounded(query, "singleLine");
        }
        catch (GeocodeRequestException ex)
        {
            return StandardErrorHelpers.CreateBadRequest(context, ex.Message);
        }

        // The forward category filter narrows candidates by their provider-supplied address type.
        // A magicKey's encoded category is honored when the request itself carries no explicit one.
        var requestedCategories = GeocodeCategoryFilter.ParseCategories(GetValue(values, "category"))
            ?? GeocodeCategoryFilter.ParseCategories(decodedMagicKey?.Category);

        if (!TryParsePositiveInt(
            GetValue(values, "maxLocations"),
            _options.Nominatim.DefaultMaxResults,
            out var maxLocations,
            out var maxLocationsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, maxLocationsError ?? "Invalid maxLocations parameter.");
        }

        if (!TryParseSpatialReference(GetValue(values, "outSR"), _options.DefaultSpatialReferenceWkid, out var outSrid))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid outSR parameter.");
        }

        if (!TryParseOutFields(GetValue(values, "outFields"), out var outFields, out var outFieldsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, outFieldsError ?? "Invalid outFields parameter.");
        }

        if (!TryParseCountryFilter(values, out var countryCodes, out var countryError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, countryError!);
        }

        try
        {
            // An explicit provider parameter wins; otherwise the magicKey's originating provider is
            // used so the suggestion resolves against the same provider that issued it.
            var requestedProviderName = GetValue(values, "provider") ?? decodedMagicKey?.Provider;
            var providerName = NormalizeProviderName(requestedProviderName);
            var resolvedProviderName = ResolveProviderName(requestedProviderName);

            if (!string.IsNullOrWhiteSpace(requestedProviderName) && TryGetProvider(resolvedProviderName) == null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, $"Geocoding provider '{requestedProviderName}' not found.");
            }

            if (!TryParseSearchExtent(GetValue(values, "searchExtent"), out var searchBounds, out var searchExtentError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, searchExtentError ?? "Invalid searchExtent parameter.");
            }

            // Forward proximity bias: an optional location/distance pair ranks nearby
            // candidates higher on providers that support proximity weighting and is gracefully
            // ignored on providers that do not (SupportsBiasing=false). location/distance are
            // validated up front so malformed values are rejected with a clear error.
            var (biasValid, biasLocation, biasDistanceMeters, biasError) = await TryParseBiasAsync(context, values, cancellationToken).ConfigureAwait(false);
            if (!biasValid)
            {
                return StandardErrorHelpers.CreateBadRequest(context, biasError ?? "Invalid location/distance parameter.");
            }

            // Structured fields (when no singleLine/magicKey) are carried alongside the flattened
            // query so structured-capable providers build a true structured request while single-line
            // providers still receive a usable query.
            var structuredAddress = decodedMagicKey is null ? BuildStructuredAddress(values) : null;

            var providerRequest = new Honua.Geocoding.Features.Geocoding.Domain.ForwardGeocodeRequest(
                Query: query,
                MaxResults: maxLocations,
                SpatialReferenceWkid: _options.DefaultSpatialReferenceWkid,
                CountryCodes: countryCodes,
                InputType: structuredAddress is not null
                    ? Honua.Geocoding.Features.Geocoding.Domain.GeocodeInputType.Structured
                    : Honua.Geocoding.Features.Geocoding.Domain.GeocodeInputType.SingleLine,
                SearchBounds: searchBounds)
            {
                StructuredAddress = structuredAddress,
                CategoryFilter = requestedCategories is null ? null : string.Join(',', requestedCategories),
                MagicKey = string.IsNullOrWhiteSpace(rawMagicKey) ? null : rawMagicKey,
                BiasLocation = biasLocation,
                BiasDistanceMeters = biasDistanceMeters
            };

            var stopwatch = Stopwatch.StartNew();
            var result = await _coordinatorService.ForwardGeocodeAsync(
                providerRequest,
                providerName,
                allowFailover: IsFailoverEntitled(context),
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (!result.IsSuccess)
            {
                var errorMessage = result.ErrorMessage ?? "Geocoding request failed";
                GeocodingLog.OperationFailed(_logger, "findAddressCandidates", resolvedProviderName, errorMessage, new InvalidOperationException(errorMessage));
                return MapCoordinatorErrorToResult(context, errorMessage, "Geocoding service error", retryAfterSeconds: GetRetryAfterSeconds(result));
            }

            var candidates = result.Data ?? [];
            var reprojectedCandidates = new List<GeocodeCandidateResponse>(candidates.Count);
            foreach (var candidate in candidates)
            {
                // category filtering narrows candidates by the provider-supplied address type. This
                // runs on the shared interface after the provider returns, so every provider that
                // labels its candidates (Nominatim, Azure Maps, Amazon Location) is filtered honestly.
                if (!GeocodeCategoryFilter.Matches(candidate.AddressType, requestedCategories))
                {
                    continue;
                }

                var projected = await TryReprojectGeocodePointAsync(context, candidate.X, candidate.Y, outSrid, cancellationToken).ConfigureAwait(false);
                if (projected is null)
                {
                    return CreateUnsupportedOutSrResult(context, outSrid);
                }

                reprojectedCandidates.Add(new GeocodeCandidateResponse
                {
                    Address = candidate.Address,
                    Score = candidate.Score,
                    Location = new GeocodePoint
                    {
                        X = projected.Value.X,
                        Y = projected.Value.Y,
                        SpatialReference = new GeocodeSpatialReference
                        {
                            Wkid = outSrid,
                            LatestWkid = outSrid
                        }
                    },
                    Attributes = ProjectAttributes(GeoServicesAddressAttributes(candidate), outFields)
                });
            }

            var response = new FindAddressCandidatesResponse
            {
                SpatialReference = new GeocodeSpatialReference
                {
                    Wkid = outSrid,
                    LatestWkid = outSrid
                },
                Candidates = [.. reprojectedCandidates]
            };

            GeocodingLog.OperationCompleted(_logger, "findAddressCandidates", result.ProviderName, response.Candidates.Length, stopwatch.Elapsed.TotalMilliseconds);

            return Results.Json(response, GeocodingJsonContext.Default.FindAddressCandidatesResponse, contentType: JsonContentType);
        }
        // Intentional broad catch: this is the request-handling boundary for findAddressCandidates;
        // the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            var providerName = ResolveProviderName(GetValue(values, "provider"));
            GeocodingLog.OperationFailed(_logger, "findAddressCandidates", providerName, ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "Geocoding request failed.");
        }
    }

    public async Task<IResult> HandleReverseGeocodeAsync(HttpContext context, string? locatorName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var locatorValidation = ValidateLocatorName(context, locatorName);
        if (locatorValidation != null)
        {
            return locatorValidation;
        }

        var (values, readError) = await TryReadGeocodeRequestValuesAsync(context, cancellationToken).ConfigureAwait(false);
        if (values is null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        if (!IsSupportedFormat(GetValue(values, "f")))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");
        }

        if (!TryParseLocation(GetValue(values, "location"), out var x, out var y, out var locationWkid))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "location is required and must be either 'x,y' or JSON {\"x\":...,\"y\":...}.");
        }

        // The input location is interpreted in its own spatialReference, defaulting to
        // WGS84 (4326) per the GeoServices reverseGeocode contract. outSR controls only the
        // spatial reference of the returned address location, never the input location.
        var inputSrid = locationWkid ?? GeocodeDefaultLocationWkid;
        if (ValidateWgs84Location(context, (x, y, inputSrid)) is { } locationBoundsError)
        {
            return locationBoundsError;
        }

        if (!TryParseSpatialReference(GetValue(values, "outSR"), inputSrid, out var outSrid))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid outSR parameter.");
        }

        if (!TryParseDistanceMeters(GetValue(values, "distance"), out var distanceMeters, out var distanceError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, distanceError ?? "Invalid distance parameter.");
        }

        var featureTypes = ParseFeatureTypes(GetValue(values, "featureTypes"));

        try
        {
            var requestedProviderName = GetValue(values, "provider");
            var providerName = NormalizeProviderName(requestedProviderName);
            var resolvedProviderName = ResolveProviderName(requestedProviderName);

            if (!string.IsNullOrWhiteSpace(requestedProviderName) && TryGetProvider(resolvedProviderName) == null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, $"Geocoding provider '{requestedProviderName}' not found.");
            }

            // The input location is expressed in its own spatial reference (inputSrid).
            // Reproject it to the provider's default reference before querying, then project
            // the match back to outSR for the response.
            var inputPoint = await TryReprojectGeocodePointAsync(context, x, y, inputSrid, _options.DefaultSpatialReferenceWkid, cancellationToken).ConfigureAwait(false);
            if (inputPoint is null)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"location spatial reference {inputSrid} is not supported for reprojection.");
            }

            if (ValidateWgs84Location(context, (inputPoint.Value.X, inputPoint.Value.Y, _options.DefaultSpatialReferenceWkid)) is { } projectedBoundsError)
            {
                return projectedBoundsError;
            }

            var langCode = GetValue(values, "langCode");
            var providerRequest = new Honua.Geocoding.Features.Geocoding.Domain.ReverseGeocodeRequest(
                inputPoint.Value.X,
                inputPoint.Value.Y,
                _options.DefaultSpatialReferenceWkid,
                distanceMeters)
            {
                LanguageCode = string.IsNullOrWhiteSpace(langCode) ? null : langCode.Trim(),
                FeatureTypes = featureTypes
            };

            var stopwatch = Stopwatch.StartNew();
            var result = await _coordinatorService.ReverseGeocodeAsync(
                providerRequest,
                providerName,
                allowFailover: IsFailoverEntitled(context),
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (!result.IsSuccess)
            {
                var errorMessage = result.ErrorMessage ?? "Reverse geocoding request failed";
                GeocodingLog.OperationFailed(_logger, "reverseGeocode", resolvedProviderName, errorMessage, new InvalidOperationException(errorMessage));
                return MapCoordinatorErrorToResult(context, errorMessage, "Reverse geocoding service error",
                    notFoundMessage: "No matching address was found for the supplied location",
                    retryAfterSeconds: GetRetryAfterSeconds(result));
            }

            var match = result.Data;
            if (match is null)
            {
                return StandardErrorHelpers.CreateNotFound(context, "No matching address was found for the supplied location.");
            }

            var matchPoint = await TryReprojectGeocodePointAsync(context, match.X, match.Y, outSrid, cancellationToken).ConfigureAwait(false);
            if (matchPoint is null)
            {
                return CreateUnsupportedOutSrResult(context, outSrid);
            }

            var address = new Dictionary<string, string?>(
                GeoServicesGeocodeAddressFields.Apply(match.Address, match.AddressType, match.StructuredAddress, match.Attributes),
                StringComparer.Ordinal);

            var response = new ReverseGeocodeResponse
            {
                Address = address,
                Location = new GeocodePoint
                {
                    X = matchPoint.Value.X,
                    Y = matchPoint.Value.Y,
                    SpatialReference = new GeocodeSpatialReference
                    {
                        Wkid = outSrid,
                        LatestWkid = outSrid
                    }
                }
            };

            GeocodingLog.OperationCompleted(_logger, "reverseGeocode", result.ProviderName, 1, stopwatch.Elapsed.TotalMilliseconds);

            return Results.Json(response, GeocodingJsonContext.Default.ReverseGeocodeResponse, contentType: JsonContentType);
        }
        // Intentional broad catch: this is the request-handling boundary for reverseGeocode;
        // the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            var providerName = ResolveProviderName(GetValue(values, "provider"));
            GeocodingLog.OperationFailed(_logger, "reverseGeocode", providerName, ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "Reverse geocoding request failed.");
        }
    }

    public async Task<IResult> HandleSuggestAsync(HttpContext context, string? locatorName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var locatorValidation = ValidateLocatorName(context, locatorName);
        if (locatorValidation != null)
        {
            return locatorValidation;
        }

        var (values, readError) = await TryReadGeocodeRequestValuesAsync(context, cancellationToken).ConfigureAwait(false);
        if (values is null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        if (!IsSupportedFormat(GetValue(values, "f")))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");
        }

        var text = GetValue(values, "text");
        if (string.IsNullOrWhiteSpace(text))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "text is required.");
        }

        try
        {
            // Cap length and distinct tokens before any provider builds a predicate per token.
            GeocodeQueryLimits.EnsureBounded(text, "text");
        }
        catch (GeocodeRequestException ex)
        {
            return StandardErrorHelpers.CreateBadRequest(context, ex.Message);
        }

        if (!TryParseCountryFilter(values, out var countryCodes, out var countryError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, countryError!);
        }

        if (!TryParsePositiveInt(
            GetValue(values, "maxSuggestions"),
            _options.Nominatim.DefaultMaxSuggestions,
            out var maxSuggestions,
            out var maxSuggestionsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, maxSuggestionsError ?? "Invalid maxSuggestions parameter.");
        }

        try
        {
            var requestedProviderName = GetValue(values, "provider");
            var providerName = NormalizeProviderName(requestedProviderName);
            var resolvedProviderName = ResolveProviderName(requestedProviderName);
            var provider = TryGetProvider(resolvedProviderName);

            // When the user explicitly requested a provider, validate it exists and supports the operation.
            // When using the default provider, let the coordinator handle failover to a capable provider.
            if (!string.IsNullOrWhiteSpace(requestedProviderName) && provider == null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, $"Geocoding provider '{requestedProviderName}' not found.");
            }

            if (!string.IsNullOrWhiteSpace(requestedProviderName) && provider != null && !provider.Capabilities.SupportsSuggest)
            {
                GeocodingLog.CapabilityNotSupported(_logger, "suggest", provider.Name);
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Suggest is not supported by the configured geocode provider.");
            }

            if (!TryParseSearchExtent(GetValue(values, "searchExtent"), out var suggestBounds, out var suggestExtentError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, suggestExtentError ?? "Invalid searchExtent parameter.");
            }

            // Forward proximity bias: location/distance bias suggestions towards a point on
            // providers that support proximity weighting, gracefully ignored elsewhere.
            var (biasValid, biasLocation, biasDistanceMeters, biasError) = await TryParseBiasAsync(context, values, cancellationToken).ConfigureAwait(false);
            if (!biasValid)
            {
                return StandardErrorHelpers.CreateBadRequest(context, biasError ?? "Invalid location/distance parameter.");
            }

            var requestedCategories = GeocodeCategoryFilter.ParseCategories(GetValue(values, "category"));

            var providerRequest = new Honua.Geocoding.Features.Geocoding.Domain.SuggestGeocodeRequest(
                Text: text.Trim(),
                MaxResults: maxSuggestions,
                CountryCodes: countryCodes,
                CategoryFilter: requestedCategories is null ? null : string.Join(',', requestedCategories))
            {
                SearchBounds = suggestBounds,
                BiasLocation = biasLocation,
                BiasDistanceMeters = biasDistanceMeters
            };

            var stopwatch = Stopwatch.StartNew();

            var result = await _coordinatorService.SuggestAsync(
                providerRequest,
                providerName,
                allowFailover: IsFailoverEntitled(context),
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (!result.IsSuccess)
            {
                var errorMessage = result.ErrorMessage ?? "Suggest request failed";
                GeocodingLog.OperationFailed(_logger, "suggest", resolvedProviderName, errorMessage, new InvalidOperationException(errorMessage));
                return MapCoordinatorErrorToResult(context, errorMessage, "Suggest service error", retryAfterSeconds: GetRetryAfterSeconds(result));
            }

            var suggestions = result.Data ?? [];
            var producingProvider = result.ProviderName;

            // Re-mint each suggestion's magicKey as a self-issued, signed, opaque token that encodes
            // the suggestion's resolvable identity (text + category + provider). The provider-internal
            // magicKey (an OSM/Azure/Amazon id) is not resolvable by findAddressCandidates, so the
            // service issues its own token that round-trips deterministically through that operation.
            // category filtering, when requested, narrows the suggestions by the provider-supplied
            // category on the shared interface (no provider exposes a suggest category parameter).
            var response = new SuggestResponse
            {
                Suggestions = [.. suggestions
                    .Where(suggestion => GeocodeCategoryFilter.Matches(suggestion.Category, requestedCategories))
                    .Select(suggestion => new GeocodeSuggestionResponse
                    {
                        Text = suggestion.Text,
                        MagicKey = GeocodeMagicKeyCodec.Encode(
                            new GeocodeMagicKey(suggestion.Text, suggestion.Category, producingProvider)),
                        IsCollection = suggestion.IsCollection
                    })]
            };

            GeocodingLog.OperationCompleted(_logger, "suggest", result.ProviderName, response.Suggestions.Length, stopwatch.Elapsed.TotalMilliseconds);

            return Results.Json(response, GeocodingJsonContext.Default.SuggestResponse, contentType: JsonContentType);
        }
        // Intentional broad catch: this is the request-handling boundary for suggest;
        // the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            var providerName = ResolveProviderName(GetValue(values, "provider"));
            GeocodingLog.OperationFailed(_logger, "suggest", providerName, ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "Suggest request failed.");
        }
    }

    public async Task<IResult> HandleBatchGeocodeAsync(HttpContext context, string? locatorName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var locatorValidation = ValidateLocatorName(context, locatorName);
        if (locatorValidation != null)
        {
            return locatorValidation;
        }

        var (values, readError) = await TryReadGeocodeRequestValuesAsync(context, cancellationToken).ConfigureAwait(false);
        if (values is null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        if (!IsSupportedFormat(GetValue(values, "f")))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");
        }

        var requestedProviderName = GetValue(values, "provider");
        var providerName = ResolveProviderName(requestedProviderName);
        var resolvedProviderName = providerName;
        var provider = TryGetProvider(providerName);

        if (!string.IsNullOrWhiteSpace(requestedProviderName) && provider == null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, $"Geocoding provider '{requestedProviderName}' not found.");
        }

        // Only block when the user explicitly requested a specific provider that lacks batch support.
        // When using the default provider, let the coordinator handle failover to a capable provider.
        if (!string.IsNullOrWhiteSpace(requestedProviderName) && provider != null && !provider.Capabilities.SupportsBatch)
        {
            GeocodingLog.CapabilityNotSupported(_logger, "geocodeAddresses", provider.Name);
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Batch geocoding is not supported by the configured geocode provider.");
        }

        // Resolve the effective provider's advertised batch cap before parsing so oversized
        // JSON arrays are rejected without allocating or regex-checking every record.
        var effectiveBatchProvider = provider ?? TryGetProvider(resolvedProviderName);
        var providerBatchCap = effectiveBatchProvider?.Capabilities.MaxBatchSize ?? 0;
        var maxBatchSize = providerBatchCap > 0 ? providerBatchCap : 100;

        // GSR clients (Python SDK batch geocoding, desktop clients) send the batch payload
        // under the "addresses" parameter, e.g. addresses={"records":[{"attributes":{...}}]}.
        // Accept that as the primary name and fall back to "records" for direct callers.
        var recordsJson = GetValue(values, "addresses") ?? GetValue(values, "records");
        var parsedRecords = ParseRecords(recordsJson, maxBatchSize);
        if (parsedRecords.Error is { } parseError)
        {
            GeocodingLog.BatchRecordsParseFailed(_logger, parseError);
            return StandardErrorHelpers.CreateBadRequest(context, parseError);
        }

        var queries = parsedRecords.Queries;
        var recordIds = parsedRecords.RecordIds;
        if (queries.Count == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "records parameter is required and must contain at least one address.");
        }

        if (queries.Count > maxBatchSize)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Batch size {queries.Count} {GeocodeLimitMetadata.BatchSizeMarker} of {maxBatchSize}.");
        }

        if (!TryParseSpatialReference(GetValue(values, "outSR"), _options.DefaultSpatialReferenceWkid, out var outSrid))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid outSR parameter.");
        }

        if (!TryParseOutFields(GetValue(values, "outFields"), out var outFields, out var outFieldsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, outFieldsError ?? "Invalid outFields parameter.");
        }

        if (!TryParseCountryFilter(values, out var countryCodes, out var countryError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, countryError!);
        }

        try
        {
            var batchRequest = new Honua.Geocoding.Features.Geocoding.Domain.BatchGeocodeRequest(
                Queries: queries,
                SpatialReferenceWkid: _options.DefaultSpatialReferenceWkid,
                CountryCodes: countryCodes);

            var stopwatch = Stopwatch.StartNew();
            var result = await _coordinatorService.BatchGeocodeAsync(
                batchRequest,
                NormalizeProviderName(requestedProviderName),
                allowFailover: IsFailoverEntitled(context),
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (!result.IsSuccess)
            {
                var errorMessage = result.ErrorMessage ?? "Batch geocoding request failed";
                GeocodingLog.OperationFailed(_logger, "geocodeAddresses", resolvedProviderName, errorMessage, new InvalidOperationException(errorMessage));
                return MapCoordinatorErrorToResult(context, errorMessage, "Batch geocoding service error", retryAfterSeconds: GetRetryAfterSeconds(result));
            }

            // The coordinator returns one candidate slot per submitted record, in request order,
            // including explicit "no match" slots (NaN coordinates) for blank or zero-candidate
            // inputs. We emit one location per candidate so the locations array stays 1:1 and in
            // order with the input records. The candidate's correlation attribute (or its position)
            // names the zero-based input index; the emitted ResultID is that record's OBJECTID, or
            // its one-based position when the record has none, as GeoServices clients correlate
            // batch results by ResultID == OBJECTID. ResultID is stamped both on the
            // location and in its attributes, for match and no-match slots alike.
            var candidates = result.Data ?? [];
            var reprojectedLocations = new List<GeocodeAddressLocation>(candidates.Count);
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                var recordIndex = ResolveResultId(candidate, index);
                var resultId = ResolveClientResultId(recordIndex, recordIds!);
                var isBlankInput = recordIndex >= 0 && recordIndex < queries.Count && string.IsNullOrWhiteSpace(queries[recordIndex]);
                var effectiveCandidate = isBlankInput
                    ? Honua.Geocoding.Features.Geocoding.Domain.GeocodeCandidate.CreateNoMatch(recordIndex)
                    : candidate;

                var isMatch = !isBlankInput && !double.IsNaN(effectiveCandidate.X) && !double.IsNaN(effectiveCandidate.Y);
                GeocodePoint? location = null;
                if (isMatch)
                {
                    var projected = await TryReprojectGeocodePointAsync(context, effectiveCandidate.X, effectiveCandidate.Y, outSrid, cancellationToken).ConfigureAwait(false);
                    if (projected is null)
                    {
                        return CreateUnsupportedOutSrResult(context, outSrid);
                    }

                    location = new GeocodePoint
                    {
                        X = projected.Value.X,
                        Y = projected.Value.Y,
                        SpatialReference = new GeocodeSpatialReference
                        {
                            Wkid = outSrid,
                            LatestWkid = outSrid
                        }
                    };
                }

                reprojectedLocations.Add(new GeocodeAddressLocation
                {
                    ResultId = resultId,
                    Address = effectiveCandidate.Address,
                    Score = effectiveCandidate.Score,
                    Location = location,
                    Attributes = WithResultId(
                        ProjectAttributes(GeoServicesAddressAttributes(effectiveCandidate), outFields),
                        resultId)
                });
            }

            var response = new GeocodeAddressesResponse
            {
                SpatialReference = new GeocodeSpatialReference
                {
                    Wkid = outSrid,
                    LatestWkid = outSrid
                },
                Locations = [.. reprojectedLocations]
            };

            GeocodingLog.OperationCompleted(_logger, "geocodeAddresses", result.ProviderName, response.Locations.Length, stopwatch.Elapsed.TotalMilliseconds);

            return Results.Json(response, GeocodingJsonContext.Default.GeocodeAddressesResponse, contentType: JsonContentType);
        }
        // Intentional broad catch: this is the request-handling boundary for geocodeAddresses;
        // the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            GeocodingLog.OperationFailed(_logger, "geocodeAddresses", resolvedProviderName, ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "Batch geocoding request failed.");
        }
    }

    private sealed record ParsedRecords(List<string> Queries, List<int?> RecordIds, string? Error);

    private static ParsedRecords ParseRecords(string? recordsJson, int maxBatchSize)
    {
        if (string.IsNullOrWhiteSpace(recordsJson))
        {
            return new([], [], "records parameter is required and must contain at least one address.");
        }

        try
        {
            using var document = JsonDocument.Parse(recordsJson);
            var root = document.RootElement;

            JsonElement recordsArray;
            if (root.ValueKind == JsonValueKind.Array)
            {
                recordsArray = root;
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("records", out var nested) && nested.ValueKind == JsonValueKind.Array)
            {
                recordsArray = nested;
            }
            else
            {
                return new([], [], "records must be a JSON array or an object with a 'records' array property.");
            }

            var recordCount = recordsArray.GetArrayLength();
            if (recordCount > maxBatchSize)
            {
                return new([], [], $"Batch size {recordCount} {GeocodeLimitMetadata.BatchSizeMarker} of {maxBatchSize}.");
            }

            var queries = new List<string>(recordCount);
            List<int?> recordIds = [.. recordsArray.EnumerateArray().Select(ExtractObjectIdFromRecord)];
            List<int>? invalidIndices = null;
            var index = 0;
            // Not a simple .Select(): the loop branches into two different accumulators
            // (queries vs. invalidIndices) keyed by the positional index, so a LINQ map
            // wouldn't preserve the dual-output/index-tracking behavior cleanly.
            foreach (var address in (recordsArray.EnumerateArray()).Select(record => ExtractAddressFromRecord(record)))
            {
                if (address is not null)
                {
                    if (!string.IsNullOrWhiteSpace(address))
                    {
                        try
                        {
                            GeocodeQueryLimits.EnsureBounded(address, "records");
                        }
                        catch (GeocodeRequestException ex)
                        {
                            return new([], [], ex.Message);
                        }

                        queries.Add(address);
                    }
                    else
                    {
                        queries.Add(string.Empty);
                    }
                }
                else
                {
                    invalidIndices ??= [];
                    invalidIndices.Add(index);
                }

                index++;
            }

            if (invalidIndices is { Count: > 0 })
            {
                var error = invalidIndices.Count == 1
                    ? $"Record at index {invalidIndices[0]} does not contain a valid address."
                    : $"Records at indices {string.Join(", ", invalidIndices)} do not contain valid addresses.";
                return new([], [], error);
            }

            if (queries.Count == 0 || queries.All(string.IsNullOrWhiteSpace))
            {
                return new([], [], "No valid address records found in the request.");
            }

            return new(queries, recordIds, null);
        }
        catch (JsonException)
        {
            return new([], [], "records parameter contains invalid JSON.");
        }
    }

    // Reads the GeoServices record correlation id (attributes.ResultID or attributes.OBJECTID, number or numeric string).
    private static int? ExtractObjectIdFromRecord(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (record.TryGetProperty("attributes", out var attributes) &&
            attributes.ValueKind == JsonValueKind.Object &&
            (TryExtractCorrelationId(attributes, "ResultID", out var attrId) ||
             TryExtractCorrelationId(attributes, "OBJECTID", out attrId)))
        {
            return attrId;
        }

        if (TryExtractCorrelationId(record, "ResultID", out var topId) ||
            TryExtractCorrelationId(record, "OBJECTID", out topId))
        {
            return topId;
        }

        return null;
    }

    private static bool TryExtractCorrelationId(JsonElement element, string propertyName, out int? id)
    {
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                id = prop.Value.ValueKind switch
                {
                    JsonValueKind.Number when prop.Value.TryGetInt32(out var number) => number,
                    JsonValueKind.String when int.TryParse(prop.Value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                    _ => null
                };
                return id.HasValue;
            }
        }

        id = null;
        return false;
    }

    private static string? ExtractAddressFromRecord(JsonElement record)
    {
        if (record.ValueKind == JsonValueKind.String)
        {
            return record.GetString() ?? string.Empty;
        }

        if (record.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Try attributes.SingleLine first
        if (record.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object)
        {
            var singleLineValue = TryGetStringPropertyCaseInsensitive(attributes, "SingleLine");
            if (!string.IsNullOrWhiteSpace(singleLineValue))
            {
                return singleLineValue;
            }

            // Concatenate structured fields
            var parts = new[]
            {
                TryGetStringPropertyCaseInsensitive(attributes, "Address"),
                TryGetStringPropertyCaseInsensitive(attributes, "City"),
                TryGetStringPropertyCaseInsensitive(attributes, "Region"),
                TryGetStringPropertyCaseInsensitive(attributes, "Postal"),
                TryGetStringPropertyCaseInsensitive(attributes, "CountryCode")
            }
            .Where(static part => !string.IsNullOrWhiteSpace(part))
            .Select(static part => part!.Trim());

            var joined = string.Join(", ", parts);
            if (!string.IsNullOrWhiteSpace(joined))
            {
                return joined;
            }

            if (HasAnyBatchAddressOrIdProperty(attributes))
            {
                return string.Empty;
            }
        }

        // Try top-level address/singleLine as fallback
        if (record.TryGetProperty("address", out var addr) && addr.ValueKind == JsonValueKind.String)
        {
            return addr.GetString() ?? string.Empty;
        }

        if (record.TryGetProperty("singleLine", out var sl) && sl.ValueKind == JsonValueKind.String)
        {
            return sl.GetString() ?? string.Empty;
        }

        return null;
    }

    private static string? TryGetStringPropertyCaseInsensitive(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var exact) && exact.ValueKind == JsonValueKind.String)
        {
            return exact.GetString();
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    private static bool HasAnyBatchAddressOrIdProperty(JsonElement attributes)
    {
        foreach (var prop in attributes.EnumerateObject())
        {
            if (string.Equals(prop.Name, "SingleLine", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "Address", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "City", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "Region", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "Postal", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "CountryCode", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "OBJECTID", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "ResultID", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryGetStringProperty(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static IResult MapCoordinatorErrorToResult(
        HttpContext context,
        string errorMessage,
        string fallbackMessage,
        string? notFoundMessage = null,
        int? retryAfterSeconds = null)
    {
        if (errorMessage.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return StandardErrorHelpers.CreateUnauthorized(context, "Authentication failed for geocoding service");
        }

        // An over-cap batch is a client error: reject with 400 carrying the advertised cap so callers
        // can chunk to a compliant size (consistent with the GeocodeServer SuggestedBatchSize hint).
        if (errorMessage.Contains(GeocodeLimitMetadata.BatchSizeMarker, StringComparison.OrdinalIgnoreCase))
        {
            return StandardErrorHelpers.CreateBadRequest(context, errorMessage);
        }

        // An exceeded rate limit is a throttling condition: reject with 429 and a Retry-After hint so
        // clients back off and retry once the window resets (advertised RateLimitPerMinute).
        if (errorMessage.Contains(GeocodeLimitMetadata.RateLimitMarker, StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("too many requests", StringComparison.OrdinalIgnoreCase))
        {
            return StandardErrorHelpers.CreateTooManyRequests(context, "Geocoding rate limit exceeded.", retryAfterSeconds);
        }

        if (errorMessage.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("bad request", StringComparison.OrdinalIgnoreCase))
        {
            return StandardErrorHelpers.CreateBadRequest(context, errorMessage);
        }

        if (notFoundMessage is not null &&
            (errorMessage.Contains("no results", StringComparison.OrdinalIgnoreCase) ||
             errorMessage.Contains("not found", StringComparison.OrdinalIgnoreCase)))
        {
            return StandardErrorHelpers.CreateNotFound(context, notFoundMessage);
        }

        if (errorMessage.Contains("no providers available", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("no provider supports", StringComparison.OrdinalIgnoreCase))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "No configured geocoding provider supports this operation.");
        }

        return StandardErrorHelpers.CreateInternalServerError(context, fallbackMessage);
    }

    private static string? NormalizeProviderName(string? providerName)
    {
        return string.IsNullOrWhiteSpace(providerName)
            ? null
            : providerName.Trim();
    }

    // Extracts the seconds-until-reset hint the coordinator attaches to a rate-limit rejection so a
    // throttled response carries an accurate Retry-After header.
    private static int? GetRetryAfterSeconds<T>(GeocodeResult<T> result)
    {
        if (result.Metadata is { } metadata &&
            metadata.TryGetValue(GeocodeLimitMetadata.RetryAfterSecondsKey, out var value) &&
            value is int seconds)
        {
            return seconds;
        }

        return null;
    }

    private string ResolveProviderName(string? providerName)
    {
        return NormalizeProviderName(providerName) ?? _options.DefaultProvider;
    }

    private Honua.Geocoding.Features.Geocoding.Abstractions.IGeocodeProvider? TryGetProvider(string? providerName)
        => string.IsNullOrWhiteSpace(providerName) ? null : _providerRegistry.GetProvider(providerName);

    private static bool IsFailoverEntitled(HttpContext context)
        => context.RequestServices
            .GetRequiredService<ILicenseEntitlementService>()
            .CheckEntitlement(FeatureCatalog.GeocodingFailoverKey)
            .IsActive;

    private IResult? ValidateLocatorName(HttpContext context, string? locatorName)
    {
        if (!_options.Enabled)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Geocoding service is disabled.");
        }

        if (string.IsNullOrWhiteSpace(locatorName))
        {
            return null;
        }

        if (!string.Equals(locatorName, _options.LocatorName, StringComparison.OrdinalIgnoreCase))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Geocode service '{locatorName}' not found.");
        }

        return null;
    }

    private static bool TryParseCountryFilter(
        IReadOnlyDictionary<string, StringValues> values,
        out string? countryCodes,
        out string? error)
    {
        error = null;
        countryCodes = GetValue(values, "countryCodes");
        if (countryCodes is not null)
        {
            if (GeocodeCountryCodes.TryParse(countryCodes, out _))
            {
                return true;
            }

            error = GeocodeCountryCodes.InvalidMessage;
            return false;
        }

        var singularCountry = GetValue(values, "countryCode");
        if (GeocodeCountryCodes.TryParseGeoServicesCountry(singularCountry, out _))
        {
            // External providers already receive the GeoServices spelling. The local
            // provider resolves its own equivalent forms without changing that contract.
            countryCodes = singularCountry;
            return true;
        }

        error = "Invalid countryCode: expected a country name or two- or three-letter ISO country code.";
        return false;
    }

    private static string? BuildForwardQuery(IReadOnlyDictionary<string, StringValues> values)
    {
        var singleLine = GetValue(values, "singleLine") ?? GetValue(values, "SingleLine");
        if (!string.IsNullOrWhiteSpace(singleLine))
        {
            return singleLine.Trim();
        }

        var structuredParts = new[]
        {
            GetValue(values, "address"),
            GetValue(values, "neighborhood"),
            GetValue(values, "city"),
            GetValue(values, "region"),
            GetValue(values, "postal"),
            GetValue(values, "countryCode")
        }
        .Where(static part => !string.IsNullOrWhiteSpace(part))
        .Select(static part => part!.Trim());

        var joined = string.Join(", ", structuredParts);
        return string.IsNullOrWhiteSpace(joined) ? null : joined;
    }

    // Maps the GSR GeocodeServer structured-input fields onto the canonical StructuredAddress so
    // structured-capable providers (Nominatim, Azure Maps, Amazon Location, local PostGIS) can build
    // a true structured provider request rather than receiving a flattened single line.
    // Returns null when a singleLine query is present (singleLine takes precedence) or when no
    // structured field was supplied, so single-line behavior is unchanged.
    private static Honua.Geocoding.Features.Geocoding.Domain.StructuredAddress? BuildStructuredAddress(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var singleLine = GetValue(values, "singleLine") ?? GetValue(values, "SingleLine");
        if (!string.IsNullOrWhiteSpace(singleLine))
        {
            return null;
        }

        var address = Trimmed(GetValue(values, "address") ?? GetValue(values, "Address"));
        var neighborhood = Trimmed(GetValue(values, "neighborhood") ?? GetValue(values, "Neighborhood"));
        var city = Trimmed(GetValue(values, "city") ?? GetValue(values, "City"));
        var region = Trimmed(GetValue(values, "region") ?? GetValue(values, "Region"));
        var postal = Trimmed(GetValue(values, "postal") ?? GetValue(values, "Postal"));
        var country = Trimmed(GetValue(values, "countryCode") ?? GetValue(values, "CountryCode"));

        if (address is null && neighborhood is null && city is null && region is null && postal is null && country is null)
        {
            return null;
        }

        return new Honua.Geocoding.Features.Geocoding.Domain.StructuredAddress
        {
            StreetName = address,
            Neighborhood = neighborhood,
            City = city,
            Region = region,
            PostalCode = postal,
            Country = country
        };
    }

    private static string? Trimmed(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Builds the GeocodeServer locatorProperties from the ACTIVE provider's capabilities so the
    // metadata is fidelity-accurate per provider: SuggestedBatchSize reflects the provider's
    // MaxBatchSize, and batch-specific properties are advertised only when the provider supports
    // batch (an unsupported capability is absent/false rather than falsely advertised).
    private GeocodeLocatorProperties BuildLocatorProperties(
        string providerName,
        Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderCapabilities capabilities)
    {
        // The handler enforces this same provider limit. Both batch properties are JSON
        // numbers in the GSR service contract; omit them when batch is unavailable.
        int? batchSize = capabilities.SupportsBatch
            ? (capabilities.MaxBatchSize > 0 ? capabilities.MaxBatchSize : 100)
            : null;
        return new GeocodeLocatorProperties
        {
            LocatorName = _options.LocatorName,
            Provider = providerName,
            SupportsSuggest = capabilities.SupportsSuggest ? "true" : "false",
            SupportsBatch = capabilities.SupportsBatch ? "true" : "false",
            MaxResultsPerRequest = capabilities.MaxResultsPerRequest.ToString(CultureInfo.InvariantCulture),
            MaxBatchSize = batchSize,
            SuggestedBatchSize = batchSize
        };
    }

    private static bool IsSupportedFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ||
           string.Equals(format, JsonFormat, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(format, PrettyJsonFormat, StringComparison.OrdinalIgnoreCase);

    private static string? GetValue(IReadOnlyDictionary<string, StringValues> values, string key)
        => values.TryGetValue(key, out var raw) ? raw.ToString() : null;

    private static async Task<(Dictionary<string, StringValues>? Values, string? Error)> TryReadGeocodeRequestValuesAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var values = FeatureServerEndpoints.ToCaseInsensitiveDictionary(context.Request.Query);

        if (!HttpMethods.IsPost(context.Request.Method) && !HttpMethods.IsPut(context.Request.Method))
        {
            return (values, null);
        }

        if (context.Request.ContentLength is 0
            || (!context.Request.HasFormContentType
                && string.IsNullOrWhiteSpace(context.Request.ContentType)
                && context.Request.ContentLength is null))
        {
            return (values, null);
        }

        var (bodyValues, error) = await FeatureServerEndpoints.TryReadRequestValuesAsync(
            context.Request,
            cancellationToken).ConfigureAwait(false);
        if (bodyValues is null)
        {
            return (null, error ?? "Invalid request body.");
        }

        foreach (var pair in bodyValues)
        {
            values[pair.Key] = pair.Value;
        }

        return (values, null);
    }

    private static bool TryParsePositiveInt(string? rawValue, int defaultValue, out int value, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            value = defaultValue;
            return true;
        }

        if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) || value <= 0)
        {
            error = "Value must be a positive integer.";
            return false;
        }

        return true;
    }

    // Parses the reverseGeocode distance parameter (a positive search radius in
    // meters). Missing/blank selects the provider default (null). Zero or negative
    // values are rejected like other GeoServices numeric validation.
    private static bool TryParseDistanceMeters(string? rawDistance, out double? distanceMeters, out string? error)
    {
        distanceMeters = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawDistance))
        {
            return true;
        }

        if (!double.TryParse(rawDistance, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
            double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed <= 0)
        {
            error = "distance must be a positive number of meters.";
            return false;
        }

        distanceMeters = parsed;
        return true;
    }

    // Parses the forward-geocode proximity-bias parameters: the GSR `location` point and
    // optional `distance` radius (meters) accepted by findAddressCandidates/suggest. The bias is
    // only meaningful when a location is supplied; the parsed location is stamped with the service's
    // default spatial reference (the GeoServices bias point convention) and the distance reuses the
    // shared positive-meters validation. A blank location yields no bias (null) even if a distance
    // is present, since a radius without a centre cannot bias results. Invalid values are rejected.
    private async ValueTask<(bool IsValid, Honua.Geocoding.Features.Geocoding.Domain.GeocodePoint? BiasLocation, double? BiasDistanceMeters, string? Error)> TryParseBiasAsync(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        var rawLocation = GetValue(values, "location");
        if (string.IsNullOrWhiteSpace(rawLocation))
        {
            return (true, null, null, null);
        }

        if (!TryParseLocation(rawLocation, out var biasX, out var biasY, out var biasWkid))
        {
            return (false, null, null, "location must be either 'x,y' or JSON {\"x\":...,\"y\":...}.");
        }

        if (!double.IsFinite(biasX) || !double.IsFinite(biasY))
        {
            return (false, null, null, "location coordinates must be finite numbers.");
        }

        var biasLon = biasX;
        var biasLat = biasY;
        if (biasWkid.HasValue && biasWkid.Value != 4326 && biasWkid.Value != 0)
        {
            if (Honua.Core.Features.Shared.Models.SpatialReferenceExtensions.IsWebMercatorSrid(biasWkid.Value))
            {
                (biasLon, biasLat) = Honua.Core.Features.Shared.Models.WebMercatorMath.WebMercatorToLonLat(biasX, biasY);
            }
            else
            {
                var transformService = context.RequestServices.GetService<ICoordinateTransformService>();
                var transformed = transformService is not null
                    ? await transformService.TransformPointAsync(biasX, biasY, biasWkid.Value, 4326, cancellationToken).ConfigureAwait(false)
                    : null;
                if (transformed is null)
                {
                    return (false, null, null, $"location spatial reference {biasWkid.Value} is not supported for reprojection.");
                }

                (biasLon, biasLat) = transformed.Value;
            }
        }

        if (!IsValidCoordinate(biasLon, biasLat))
        {
            return (false, null, null, "location coordinates are outside valid geographic bounds [-180, 180] x [-90, 90].");
        }

        if (!TryParseDistanceMeters(GetValue(values, "distance"), out var distanceMeters, out var distanceError))
        {
            return (false, null, null, distanceError ?? "Invalid distance parameter.");
        }

        var biasLocation = new Honua.Geocoding.Features.Geocoding.Domain.GeocodePoint(biasLon, biasLat, _options.DefaultSpatialReferenceWkid);
        return (true, biasLocation, distanceMeters, null);
    }

    private static IResult? ValidateWgs84Location(HttpContext context, (double X, double Y, int Srid) point)
        => !double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
            (point.Srid == GeocodeDefaultLocationWkid && !IsValidCoordinate(point.X, point.Y))
            ? StandardErrorHelpers.CreateBadRequest(
                context,
                "location longitude must be between -180 and 180 and latitude must be between -90 and 90.")
            : null;

    private static bool IsValidCoordinate(double longitude, double latitude)
        => double.IsFinite(longitude)
            && double.IsFinite(latitude)
            && longitude >= -180.0
            && longitude <= 180.0
            && latitude >= -90.0
            && latitude <= 90.0;

    // Parses the reverseGeocode featureTypes parameter (a comma-delimited list of
    // GSR feature-type tokens, e.g. "PointAddress,StreetAddress"). Missing/blank
    // selects every feature type (null). Empty tokens are ignored rather than
    // rejected, matching the GSR lenient treatment of this filter.
    private static string[]? ParseFeatureTypes(string? rawFeatureTypes)
    {
        if (string.IsNullOrWhiteSpace(rawFeatureTypes))
        {
            return null;
        }

        var tokens = rawFeatureTypes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return tokens.Length == 0 ? null : tokens;
    }

    private ValueTask<(double X, double Y)?> TryReprojectGeocodePointAsync(
        HttpContext context,
        double x,
        double y,
        int outSrid,
        CancellationToken cancellationToken)
        => TryReprojectGeocodePointAsync(context, x, y, _options.DefaultSpatialReferenceWkid, outSrid, cancellationToken);

    private static ValueTask<(double X, double Y)?> TryReprojectGeocodePointAsync(
        HttpContext context,
        double x,
        double y,
        int fromSrid,
        int toSrid,
        CancellationToken cancellationToken)
    {
        if (fromSrid == toSrid)
        {
            return ValueTask.FromResult<(double X, double Y)?>((x, y));
        }

        var transformService = context.RequestServices.GetRequiredService<ICoordinateTransformService>();
        return transformService.TransformPointAsync(x, y, fromSrid, toSrid, cancellationToken);
    }

    private static IResult CreateUnsupportedOutSrResult(HttpContext context, int outSrid)
        => StandardErrorHelpers.CreateBadRequest(
            context,
            $"outSR={outSrid} is not supported for reprojection.");

    // Parses the GSR outFields parameter. Missing/blank or "*" selects every
    // available attribute (fields = null). An explicit comma list selects only the
    // named fields; an empty token (e.g. "a,,b") is rejected like FeatureServer.
    private static bool TryParseOutFields(string? rawOutFields, out string[]? fields, out string? error)
    {
        fields = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawOutFields))
        {
            return true;
        }

        var tokens = rawOutFields.Split(',');
        var selected = new List<string>(tokens.Length);
        // Not a simple .Select(): the loop short-circuits with early returns (empty-field
        // error, "*" wildcard) that a LINQ map/filter chain can't replicate.
        foreach (var trimmed in (tokens).Select(token => token.Trim()))
        {
            if (trimmed.Length == 0)
            {
                error = "outFields parameter contains an empty field name.";
                return false;
            }

            if (trimmed == "*")
            {
                // "*" anywhere in the list means "all fields".
                fields = null;
                return true;
            }

            selected.Add(trimmed);
        }

        fields = [.. selected];
        return true;
    }

    // Resolves the ResultID that correlates a batch candidate back to its submitted record.
    // Providers stamp the originating input index into the candidate's ResultID attribute; this
    // value is authoritative. When it is missing or unparseable we fall back to the candidate's
    // positional index, which is also the input index because batch results are 1:1 and ordered.
    private static int ResolveResultId(Honua.Geocoding.Features.Geocoding.Domain.GeocodeCandidate candidate, int positionalIndex)
    {
        if (candidate.Attributes.TryGetValue(Honua.Geocoding.Features.Geocoding.Domain.GeocodeCandidate.ResultIdAttribute, out var raw) &&
            !string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return positionalIndex;
    }

    // Maps a zero-based input index to the ResultID a GeoServices client expects: the submitted
    // record's OBJECTID, or the one-based position when the record carried none.
    private static int ResolveClientResultId(int inputIndex, List<int?> recordIds)
        => inputIndex >= 0 && inputIndex < recordIds.Count && recordIds[inputIndex] is { } objectId
            ? objectId
            : inputIndex + 1;

    private static Dictionary<string, string?> WithResultId(IReadOnlyDictionary<string, string?> attributes, int resultId)
        => new(attributes, StringComparer.Ordinal)
        {
            [Honua.Geocoding.Features.Geocoding.Domain.GeocodeCandidate.ResultIdAttribute] = resultId.ToString(CultureInfo.InvariantCulture)
        };

    private static IReadOnlyDictionary<string, string?> GeoServicesAddressAttributes(
        Honua.Geocoding.Features.Geocoding.Domain.GeocodeCandidate candidate)
        => GeoServicesGeocodeAddressFields.Apply(
            candidate.Address,
            candidate.AddressType,
            candidate.StructuredAddress,
            candidate.Attributes);

    // Projects a provider attribute bag down to the requested outFields, matching
    // field names case-insensitively and preserving the original key casing.
    // A null selection returns the attributes unchanged.
    private static IReadOnlyDictionary<string, string?> ProjectAttributes(
        IReadOnlyDictionary<string, string?> attributes,
        string[]? fields)
    {
        if (fields is null || fields.Length == 0)
        {
            return attributes;
        }

        var requested = new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase);
        var projected = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var pair in attributes.Where(pair => requested.Contains(pair.Key)))
        {
            projected[pair.Key] = pair.Value;
        }

        return projected;
    }

    // Parses the GeoServices outSR parameter. GSR clients (browser SDK batch
    // geocoding, desktop clients) serialize a configured output spatial reference
    // as the canonical GSR JSON object —
    // outSR={"wkid":4326} or {"latestWkid":...} — not just a bare WKID integer.
    // Delegate to the shared SpatialReferenceHelpers parser so both the bare-int
    // and JSON spatial-reference forms are accepted consistently with the rest of
    // the GeoServices surface. Missing/blank selects the default WKID.
    private static bool TryParseSpatialReference(string? rawOutSpatialReference, int defaultWkid, out int wkid)
    {
        if (string.IsNullOrWhiteSpace(rawOutSpatialReference))
        {
            wkid = defaultWkid;
            return true;
        }

        var parsed = Honua.Infrastructure.Services.SpatialReferenceHelpers.TryParseSrid(rawOutSpatialReference);
        if (parsed is > 0)
        {
            wkid = parsed.Value;
            return true;
        }

        wkid = 0;
        return false;
    }

    private bool TryParseSearchExtent(
        string? rawExtent,
        out Honua.Geocoding.Features.Geocoding.Domain.GeocodeBounds? bounds,
        out string? error)
    {
        bounds = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawExtent))
        {
            return true;
        }

        var trimmed = rawExtent.Trim();

        double xmin, ymin, xmax, ymax;
        var extentWkid = _options.DefaultSpatialReferenceWkid;

        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                var root = document.RootElement;

                if (!TryReadCoordinate(root, "xmin", out xmin) ||
                    !TryReadCoordinate(root, "ymin", out ymin) ||
                    !TryReadCoordinate(root, "xmax", out xmax) ||
                    !TryReadCoordinate(root, "ymax", out ymax))
                {
                    error = "searchExtent must contain numeric xmin, ymin, xmax, and ymax values.";
                    return false;
                }

                if (root.TryGetProperty("spatialReference", out var sr) && sr.ValueKind == JsonValueKind.Object)
                {
                    if (sr.TryGetProperty("wkid", out var wkidElement) && wkidElement.ValueKind == JsonValueKind.Number &&
                        wkidElement.TryGetInt32(out var parsedWkid))
                    {
                        extentWkid = parsedWkid;
                    }
                    else if (sr.TryGetProperty("latestWkid", out var latestElement) && latestElement.ValueKind == JsonValueKind.Number &&
                             latestElement.TryGetInt32(out var parsedLatest))
                    {
                        extentWkid = parsedLatest;
                    }
                }
            }
            catch (JsonException)
            {
                error = "searchExtent contains invalid JSON.";
                return false;
            }
        }
        else
        {
            var parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 4 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out xmin) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out ymin) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out xmax) ||
                !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out ymax))
            {
                error = "searchExtent must be 'xmin,ymin,xmax,ymax' or a JSON envelope.";
                return false;
            }
        }

        if (extentWkid != _options.DefaultSpatialReferenceWkid)
        {
            error = $"Only searchExtent in spatial reference {_options.DefaultSpatialReferenceWkid} is currently supported.";
            return false;
        }

        if (!double.IsFinite(xmin) || !double.IsFinite(ymin) || !double.IsFinite(xmax) || !double.IsFinite(ymax))
        {
            error = "searchExtent coordinates must be finite numbers.";
            return false;
        }

        if (xmin > xmax || ymin > ymax)
        {
            error = "searchExtent is invalid: xmin/ymin must not exceed xmax/ymax.";
            return false;
        }

        bounds = new Honua.Geocoding.Features.Geocoding.Domain.GeocodeBounds(xmin, ymin, xmax, ymax, extentWkid);
        return true;
    }

    private static bool TryParseLocation(string? rawLocation, out double x, out double y)
        => TryParseLocation(rawLocation, out x, out y, out _);

    // The output spatial reference is never used to interpret the input location.
    private static bool TryParseLocation(string? rawLocation, out double x, out double y, out int? inputWkid)
    {
        x = default;
        y = default;
        inputWkid = null;

        if (string.IsNullOrWhiteSpace(rawLocation))
        {
            return false;
        }

        var trimmed = rawLocation.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                var root = document.RootElement;

                if (root.TryGetProperty("spatialReference", out var sr) && sr.ValueKind == JsonValueKind.Object)
                {
                    if (sr.TryGetProperty("wkid", out var wkidElement) && wkidElement.ValueKind == JsonValueKind.Number &&
                        wkidElement.TryGetInt32(out var parsedWkid) && parsedWkid > 0)
                    {
                        inputWkid = parsedWkid;
                    }
                    else if (sr.TryGetProperty("latestWkid", out var latestElement) && latestElement.ValueKind == JsonValueKind.Number &&
                             latestElement.TryGetInt32(out var parsedLatest) && parsedLatest > 0)
                    {
                        inputWkid = parsedLatest;
                    }
                }

                if (TryReadCoordinate(root, "x", out x) && TryReadCoordinate(root, "y", out y))
                {
                    return true;
                }

                if (TryReadCoordinate(root, "lon", out x) && TryReadCoordinate(root, "lat", out y))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                return false;
            }

            return false;
        }

        var parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        return double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)
            && double.IsFinite(x)
            && double.IsFinite(y);
    }

    private static bool TryReadCoordinate(JsonElement root, string name, out double value)
    {
        value = default;
        if (!root.TryGetProperty(name, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number)
        {
            return property.TryGetDouble(out value) && double.IsFinite(value);
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            return double.TryParse(property.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && double.IsFinite(value);
        }

        return false;
    }
}

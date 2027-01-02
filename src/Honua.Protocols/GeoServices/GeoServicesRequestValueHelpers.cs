// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices;

internal static class GeoServicesRequestValueHelpers
{
    internal const string UnsupportedMediaTypeErrorPrefix = "__unsupported_media_type__:";
    private const string QueryTimeoutTokenKey = "GeoServicesQueryTimeoutToken";

    internal static readonly FrozenSet<string> LayerQueryAllowedParameters = new[]
        {
            "where",
            "objectIds",
            "outFields",
            "orderByFields",
            "geometry",
            "inSR",
            "outSR",
            "geometryType",
            "spatialRel",
            "relationParam",
            "units",
            "f",
            "resultOffset",
            "resultRecordCount",
            "nearestCount",
            "distance",
            "returnGeometry",
            "returnIdsOnly",
            "returnCountOnly",
            "returnExtentOnly",
            "returnDistance",
            "returnCentroid",
            "returnDistinctValues",
            "returnZ",
            "returnM",
            "returnTrueCurves",
            "returnExceededLimitFeatures",
            "time",
            // The GSR API for Python (arcgis 2.4.x) serializes the query(time_filter=)
            // kwarg to the "timeFilter" query parameter. Accept it as an alias of "time"
            // so the Python SDK's time-aware queries are not rejected with HTTP 400.
            "timeFilter",
            "timeRelation",
            "geometryPrecision",
            "maxAllowableOffset",
            "resultType",
            "outStatistics",
            "groupByFieldsForStatistics",
            "having",
            "havingClause",
            "sqlFormat",
            "gdbVersion",
            "quantizationParameters",
            "datumTransformation",
            "coordinateEpoch",
            // Standard GSR layer-query parameters that desktop clients and Python
            // SDKs send by default. Accepted so those clients can
            // query Honua; unsupported ones are ignored rather than rejected.
            "returnAllRecords",
            "datumTransformations",
            "historicMoment",
            "multipatchOption",
            "featureEncoding",
            "parameterValues",
            "rangeValues",
            // The GSR .NET Runtime SDK (ServiceFeatureTable.LoadAsync) sends
            // returnAdvancedSymbols on layer queries; accept-and-ignore so the
            // entire .NET FeatureServer client is not blocked with a 400.
            "returnAdvancedSymbols",
            // GSR portal-token auth passes the token as a query parameter.
            // Auth middleware (PortalTokenAuthenticationHandler) consumes it before
            // routing; accept-and-ignore here so token-bearing requests are not
            // rejected with 400 before authentication can run.
            "token",
            // GSR client SDKs 4.x FeatureLayer tile queries include cacheHint and
            // maxRecordCountFactor alongside the already-accepted tile parameters.
            "cacheHint",
            "maxRecordCountFactor",
            // query.returnQueryGeometry is serialized by some GSR clients.
            "returnQueryGeometry",
            // arcgis-python sends timeReferenceUnknownClient on time-aware queries.
            "timeReferenceUnknownClient",
            "defaultSR",
            // Accepted and ignored: returnEnvelope is a documented layer-query flag, and
            // browser clients add "_" as a cache-buster.
            "returnEnvelope",
            "_"
        }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static readonly FrozenSet<string> ServiceQueryAllowedParameters = LayerQueryAllowedParameters
        .Append("layerId")
        .Append("layers")
        .Append("layerDefs")
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly ISet<string> SupportedRequestContentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "application/json",
        "application/*+json",
        "application/x-www-form-urlencoded",
        "multipart/form-data"
    };

    internal static async Task<(IReadOnlyDictionary<string, StringValues>? Values, string? Error)> TryReadRequestValuesAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken);
            var values = form.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            return (values, null);
        }

        if (request.ContentLength is 0)
        {
            return (null, "Request body is required.");
        }

        if (!TryValidateRequestContentType(request, out var receivedContentType))
        {
            return (null, UnsupportedMediaTypeErrorPrefix + (receivedContentType ?? "(missing)"));
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, "Invalid request body.");
            }

            var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var converted = ConvertJsonValue(property.Value);
                if (!StringValues.IsNullOrEmpty(converted))
                {
                    values[property.Name] = converted;
                }
            }

            return (values, null);
        }
        catch (JsonException)
        {
            return (null, "Invalid JSON payload.");
        }
    }

    internal static async Task<(IReadOnlyDictionary<string, StringValues>? Values, string? Error)> TryReadOptionalRequestValuesAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType && request.ContentLength is 0)
        {
            return (new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase), null);
        }

        return await TryReadRequestValuesAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal static bool TryValidateRequestContentType(HttpRequest request, out string? receivedContentType)
    {
        receivedContentType = null;

        if (request.HasFormContentType)
        {
            return true;
        }

        if (request.ContentLength is 0)
        {
            return true;
        }

        if (IsSupportedJsonContentType(request.ContentType))
        {
            return true;
        }

        receivedContentType = string.IsNullOrWhiteSpace(request.ContentType)
            ? "(missing)"
            : request.ContentType.Split(';', 2)[0].Trim();
        return false;
    }

    internal static bool TryGetUnsupportedMediaType(string? error, out string? receivedContentType)
    {
        receivedContentType = null;

        if (string.IsNullOrWhiteSpace(error) ||
            !error.StartsWith(UnsupportedMediaTypeErrorPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        receivedContentType = error[UnsupportedMediaTypeErrorPrefix.Length..];
        return true;
    }

    internal static IResult CreateUnsupportedRequestContentTypeResult(HttpContext context, string? receivedContentType)
    {
        return ValidationErrorHelpers.CreateUnsupportedMediaType(
            context,
            receivedContentType ?? "(missing)",
            SupportedRequestContentTypes);
    }

    internal static Dictionary<string, StringValues> ToCaseInsensitiveDictionary(IQueryCollection values)
    {
        if (values.Count == 0)
        {
            return new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        }

        return values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    internal static string? GetValueString(IReadOnlyDictionary<string, StringValues> values, string key)
        => values.TryGetValue(key, out var raw) ? raw.ToString() : null;

    internal static async Task<string?> ReadFormValueOrDefaultAsync(
        HttpRequest request, string key, string? fallback, CancellationToken cancellationToken)
    {
        if (HttpMethods.IsPost(request.Method) && request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            if (form.TryGetValue(key, out var value))
            {
                return value.ToString();
            }
        }

        return fallback;
    }

    internal static CancellationToken GetTimeoutAwareCancellationToken(HttpContext context)
    {
        if (context.Items.TryGetValue(QueryTimeoutTokenKey, out var existing) && existing is CancellationToken cachedToken)
        {
            return cachedToken;
        }

        var limits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value;
        var queryTimeout = limits.Query.QueryTimeout;

        var baseToken = GetRequestTimeoutCancellationToken(context);

        if (queryTimeout <= TimeSpan.Zero)
        {
            context.Items[QueryTimeoutTokenKey] = baseToken;
            return baseToken;
        }

        // Not a `using`: .Token must outlive this method and stay valid for the rest of the
        // request pipeline (it is cached in context.Items and returned to the caller), so
        // disposal is deferred to the response's own lifetime via RegisterForDispose.
        var timeoutCts = CreateTimeoutSource(queryTimeout);
        var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(baseToken, timeoutCts.Token);
        context.Response.RegisterForDispose(timeoutCts);
        context.Response.RegisterForDispose(combinedCts);

        context.Items[QueryTimeoutTokenKey] = combinedCts.Token;
        return combinedCts.Token;
    }

    // Bounded by the client connection and the request timeout only, for work that must not stop at the
    // shorter query timeout once it has started committing.
    internal static CancellationToken GetRequestTimeoutCancellationToken(HttpContext context)
        => context.Items.TryGetValue("LimitsTimeoutToken", out var tokenObj) && tokenObj is CancellationToken timeoutToken
            ? timeoutToken
            : context.RequestAborted;

    private static CancellationTokenSource CreateTimeoutSource(TimeSpan timeout) => new(timeout);

    internal static bool TryValidateAllowedParameters(
        IQueryCollection query,
        ICommonQueryValidator queryValidator,
        FrozenSet<string> allowedParameters,
        out string? error)
    {
        error = QueryParameterValidationHelpers.GetValidationError(
            queryValidator,
            query.Keys.Where(static key => !key.Equals("callback", StringComparison.OrdinalIgnoreCase)).ToArray(),
            allowedParameters);
        return error == null;
    }

    internal static bool TryValidateAllowedParameters(
        IReadOnlyDictionary<string, StringValues> values,
        ICommonQueryValidator queryValidator,
        FrozenSet<string> allowedParameters,
        out string? error)
    {
        error = QueryParameterValidationHelpers.GetValidationError(
            queryValidator,
            values.Keys.Where(static key => !key.Equals("callback", StringComparison.OrdinalIgnoreCase)).ToArray(),
            allowedParameters);
        return error == null;
    }

    private static StringValues ConvertJsonValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Array => ConvertJsonArrayValue(element),
            JsonValueKind.String => new StringValues(element.GetString() ?? string.Empty),
            JsonValueKind.Number => new StringValues(element.ToString()),
            JsonValueKind.True => new StringValues("true"),
            JsonValueKind.False => new StringValues("false"),
            JsonValueKind.Object => new StringValues(element.GetRawText()),
            _ => StringValues.Empty
        };
    }

    private static StringValues ConvertJsonArrayValue(JsonElement element)
    {
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                return new StringValues(element.GetRawText());
            }
        }

        return new StringValues(element.EnumerateArray().Select(item => item.ToString()).ToArray());
    }

    private static bool IsSupportedJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var mediaType = contentType.Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }
}

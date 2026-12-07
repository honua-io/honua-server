// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.Shared.Services;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.ServiceDefaults;

namespace Honua.Infrastructure.Models;

// This formatter must not reference a protocol assembly; a protocol that owns its envelope plugs in through a delegate.
internal static class StandardErrorResponseFormatter
{
    internal const string WfsRequestVersionItemKey = "Honua.Wfs.RequestVersion";

    internal static Func<HttpContext, StandardErrorResponse, ErrorResponseFormatterOptions, IResult>? ODataErrorFormatterOverride { get; set; }

    internal static Action<HttpContext, StandardErrorResponse>? RecentErrorBufferRecordOverride { get; set; }

    internal static IResult FormatError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions? options = null)
    {
        options ??= new ErrorResponseFormatterOptions();

        TryRecordRecentError(context, errorResponse);
        var result = FormatProtocolError(context, errorResponse, options);
        if (errorResponse.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
        {
            // Apply after protocol formatting so AdditionalHeaders cannot make an
            // authentication error cacheable, including GeoServices HTTP 200 errors.
            AuthenticationResponseCachePolicy.PreventStorage(context);
        }

        // The envelope's logical error code can differ from the transport status
        // (GeoServices errors are HTTP 200). Observe the selected result, including
        // protocol aliases, instead of inferring transport semantics from the path.
        var httpStatusCode = (result as IStatusCodeHttpResult)?.StatusCode ?? errorResponse.StatusCode;
        var errorCode = result is IValueHttpResult { Value: ApiErrorResponse apiError }
            ? apiError.Error.Code
            : errorResponse.StatusCode;
        RecordErrorTelemetry(context, errorCode, httpStatusCode);
        return result;
    }

    private static IResult FormatProtocolError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        var path = GeoServicesServiceRoutes.RoutingPath(context);

        if (ProtocolRequestClassifier.IsOData(path))
        {
            return FormatODataError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsWmsAlias(path))
        {
            return FormatWmsAliasError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsWmtsAlias(path))
        {
            return FormatWmtsError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsWcs(path))
        {
            return FormatWcsError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsWps(path))
        {
            return FormatWcsError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsOgcServiceAlias(path))
        {
            return FormatWfsError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsOgc(path))
        {
            return FormatOgcError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsWfs(path))
        {
            return FormatWfsError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsAdmin(path))
        {
            return FormatAdminError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsVectorTileRoute(path))
        {
            return FormatGenericError(context, errorResponse, options);
        }

        if (ProtocolRequestClassifier.IsGeoServices(path))
        {
            return FormatGeoServicesError(context, errorResponse, options);
        }

        // Default to generic Problem Details format
        return FormatGenericError(context, errorResponse, options);
    }

    internal static Task WriteErrorAsync(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions? options = null)
    {
        var result = FormatError(context, errorResponse, options);
        return result.ExecuteAsync(context);
    }

    private static IResult FormatODataError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        var formatter = ODataErrorFormatterOverride;
        if (formatter is null)
        {
            return FormatGenericError(context, errorResponse, options);
        }
        AddResponseHeaders(context, options);
        return formatter(context, errorResponse, options);
    }

    private static IResult FormatOgcError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        AddResponseHeaders(context, options);
        return FormatProblem(context, "about:blank", errorResponse, options);
    }

    private static IResult FormatWfsError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        AddResponseHeaders(context, options);
        // Authentication/authorization failures use the AccessDenied code the WFS handler
        // emits for its own access checks, so a rejected credential (missing, invalid or
        // expired token) is recognisable whichever layer refused it.
        var exceptionCode = !string.IsNullOrWhiteSpace(options.WfsExceptionCode)
            ? options.WfsExceptionCode
            : IsAuthenticationFailure(errorResponse)
                ? AccessDeniedExceptionCode
                : MapWfsCode(errorResponse);
        var locatorAttribute = string.IsNullOrWhiteSpace(options.WfsExceptionLocator)
            ? string.Empty
            : $" locator=\"{EscapeForXml(options.WfsExceptionLocator)}\"";

        // PA-076: Select the version-appropriate exception envelope based on the VERSION query parameter.
        // WFS 1.0.0 → ogc:ServiceExceptionReport; WFS 1.1.0 → OWS 1.0 ows:ExceptionReport;
        // WFS 2.0.0 / absent → OWS 1.1 ows:ExceptionReport (current default, language required).
        var wfsVersion = context.Items.TryGetValue(WfsRequestVersionItemKey, out var parsedVersion)
            ? parsedVersion as string
            : context.Request.Query.TryGetValue("VERSION", out var versionValue)
                ? versionValue.ToString()
                : context.Request.Query.TryGetValue("version", out var versionLowerValue)
                    ? versionLowerValue.ToString()
                    : null;

        string xmlContent;
        if (string.Equals(wfsVersion, "1.0.0", StringComparison.Ordinal))
        {
            xmlContent = $$"""
                <?xml version="1.0" encoding="UTF-8"?>
                <ogc:ServiceExceptionReport xmlns:ogc="http://www.opengis.net/ogc" version="1.2.0">
                  <ogc:ServiceException code="{{EscapeForXml(exceptionCode!)}}"{{locatorAttribute}}>{{EscapeForXml(BuildDetailWithExtras(errorResponse, options))}}</ogc:ServiceException>
                </ogc:ServiceExceptionReport>
                """;
        }
        else if (string.Equals(wfsVersion, "1.1.0", StringComparison.Ordinal))
        {
            xmlContent = $$"""
                <?xml version="1.0" encoding="UTF-8"?>
                <ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows" version="1.1.0">
                  <ows:Exception exceptionCode="{{EscapeForXml(exceptionCode!)}}"{{locatorAttribute}}>
                    <ows:ExceptionText>{{EscapeForXml(BuildDetailWithExtras(errorResponse, options))}}</ows:ExceptionText>
                  </ows:Exception>
                </ows:ExceptionReport>
                """;
        }
        else
        {
            // WFS 2.0.0 or no version: OWS 1.1 namespace (language attr is required by the XSD).
            xmlContent = $$"""
                <?xml version="1.0" encoding="UTF-8"?>
                <ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/1.1" version="2.0.0" language="en">
                  <ows:Exception exceptionCode="{{EscapeForXml(exceptionCode!)}}"{{locatorAttribute}}>
                    <ows:ExceptionText>{{EscapeForXml(BuildDetailWithExtras(errorResponse, options))}}</ows:ExceptionText>
                  </ows:Exception>
                </ows:ExceptionReport>
                """;
        }

        return Results.Content(
            xmlContent,
            "application/xml",
            System.Text.Encoding.UTF8,
            errorResponse.StatusCode);
    }

    private static IResult FormatWcsError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        AddResponseHeaders(context, options);
        var exceptionCode = string.IsNullOrWhiteSpace(options.WcsExceptionCode)
            ? MapWfsCode(errorResponse)
            : options.WcsExceptionCode;
        var locatorAttribute = string.IsNullOrWhiteSpace(options.WfsExceptionLocator)
            ? string.Empty
            : $" locator=\"{EscapeForXml(options.WfsExceptionLocator)}\"";
        var xmlContent = $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/2.0"
                                 xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                 version="2.0.0"
                                 xsi:schemaLocation="http://www.opengis.net/ows/2.0 http://schemas.opengis.net/ows/2.0/owsExceptionReport.xsd">
              <ows:Exception exceptionCode="{{EscapeForXml(exceptionCode!)}}"{{locatorAttribute}}>
                <ows:ExceptionText>{{EscapeForXml(BuildDetailWithExtras(errorResponse, options))}}</ows:ExceptionText>
              </ows:Exception>
            </ows:ExceptionReport>
            """;

        return Results.Content(
            xmlContent,
            "application/xml",
            System.Text.Encoding.UTF8,
            errorResponse.StatusCode);
    }

    private static IResult FormatWmtsError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        AddResponseHeaders(context, options);
        // Middleware and resource-policy refusals retain a typed auth code,
        // just as WFS does; explicit protocol codes still take precedence.
        var exceptionCode = !string.IsNullOrWhiteSpace(options.WmtsExceptionCode)
            ? options.WmtsExceptionCode
            : IsAuthenticationFailure(errorResponse)
                ? AccessDeniedExceptionCode
                : MapWfsCode(errorResponse);
        var locatorAttribute = string.IsNullOrWhiteSpace(options.WfsExceptionLocator)
            ? string.Empty
            : $" locator=\"{EscapeForXml(options.WfsExceptionLocator)}\"";
        var xmlContent = $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/1.1"
                                 xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                 version="1.0.0"
                                 xsi:schemaLocation="http://www.opengis.net/ows/1.1 http://schemas.opengis.net/ows/1.1.0/owsExceptionReport.xsd">
              <ows:Exception exceptionCode="{{EscapeForXml(exceptionCode!)}}"{{locatorAttribute}}>
                <ows:ExceptionText>{{EscapeForXml(BuildDetailWithExtras(errorResponse, options))}}</ows:ExceptionText>
              </ows:Exception>
            </ows:ExceptionReport>
            """;

        return Results.Content(
            xmlContent,
            "application/xml",
            System.Text.Encoding.UTF8,
            errorResponse.StatusCode);
    }

    // A WMS alias infrastructure error is an HTTP 200 service-exception report, except an authentication failure, which stays 401 or 403 so it matches the handler.
    private static IResult FormatWmsAliasError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        AddResponseHeaders(context, options);
        if (string.IsNullOrWhiteSpace(options.WmsExceptionCode) && IsAuthenticationFailure(errorResponse))
        {
            return WmsServiceExceptionReport.CreateXmlResult(
                context,
                AccessDeniedExceptionCode,
                BuildDetailWithExtras(errorResponse, options),
                errorResponse.StatusCode);
        }

        var exceptionCode = string.IsNullOrWhiteSpace(options.WmsExceptionCode)
            ? MapWmsAliasCode(errorResponse)
            : options.WmsExceptionCode;
        var xmlContent = $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ServiceExceptionReport xmlns="http://www.opengis.net/ogc"
                                    xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                    version="1.3.0">
              <ServiceException code="{{EscapeForXml(exceptionCode)}}">{{EscapeForXml(BuildDetailWithExtras(errorResponse, options))}}</ServiceException>
            </ServiceExceptionReport>
            """;
        // WMS 1.3.0 §7.3.3.4: ServiceExceptionReport MUST be returned with HTTP 200 OK.
        return Results.Content(xmlContent, "application/xml", System.Text.Encoding.UTF8, StatusCodes.Status200OK);
    }

    private static string MapWmsAliasCode(StandardErrorResponse errorResponse)
    {
        return errorResponse.StatusCode switch
        {
            StatusCodes.Status404NotFound => "LayerNotDefined",
            StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden => AccessDeniedExceptionCode,
            StatusCodes.Status413PayloadTooLarge => "NoApplicableCode",
            StatusCodes.Status400BadRequest => "InvalidParameterValue",
            _ => "NoApplicableCode"
        };
    }

    private static IResult FormatAdminError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        AddResponseHeaders(context, options);
        return FormatProblem(context, "https://honua.io/problems/admin", errorResponse, options);
    }

    private static IResult FormatGeoServicesError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        var details = BuildGeoServicesDetails(context, errorResponse, options);

        // PA-167: Use explicit GeoServices body code when provided (e.g. 498 InvalidToken / 499 TokenRequired).
        // Otherwise map HTTP 401 → 499 (TokenRequired) per the Esri ArcGIS REST API spec; all other codes
        // map 1-to-1 from the HTTP status. The HTTP 401 body code of plain 401 is never emitted in
        // conformant Esri responses — clients rely on 498/499 to trigger credential-prompt flows.
        // HTTP 501 maps to body code 501 (NotImplemented) so not-implemented operations stay
        // distinguishable from a 500 server fault; see GeoServicesErrorCodes.FromHttpStatusCode.
        var bodyCode = options.GeoServicesBodyCode ?? (
            errorResponse.StatusCode == StatusCodes.Status401Unauthorized
                ? GeoServicesErrorCodes.TokenRequired
                : GeoServicesErrorCodes.FromHttpStatusCode(errorResponse.StatusCode));

        var apiErrorResponse = new ApiErrorResponse
        {
            Error = new GeoServicesError
            {
                Code = bodyCode,
                Message = errorResponse.Title,
                Details = details?.Length > 0 ? details : null,
                Retryable = options.Retryable,
                RetryAfterSeconds = options.RetryAfterSeconds,
            }
        };

        AddResponseHeaders(context, options);

        // The envelope usually travels as HTTP 200, which the output cache would otherwise
        // store like a success. Mark it so the shared base policy refuses storage without parsing
        // the body; policies that deliberately cache a deterministic refusal read the code back.
        BypassOutputCacheOnErrorEnvelopePolicy.MarkErrorEnvelope(context, bodyCode);

        // Honua normally carries GeoServices errors in an HTTP 200 ArcGIS envelope.
        // QGIS's FeatureServer edit provider treats a 200 response without edit results as
        // success, even when it contains error.code=403. Explicitly registered mutation
        // endpoints therefore retain the envelope and also expose authorization denial in
        // the transport. Missing/invalid token challenges (498/499) are unchanged.
        var forbiddenUsesHttpStatus = errorResponse.StatusCode == StatusCodes.Status403Forbidden &&
            bodyCode == StatusCodes.Status403Forbidden &&
            context.GetEndpoint()?.Metadata.GetMetadata<GeoServicesForbiddenHttpStatusMetadata>() is not null;

        return Results.Json(
            apiErrorResponse,
            LimitsEnforcementJsonContext.Default.ApiErrorResponse,
            statusCode: options.GeoServicesUseHttpStatus || forbiddenUsesHttpStatus
                ? errorResponse.StatusCode
                : StatusCodes.Status200OK);
    }

    private static IResult FormatGenericError(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        AddResponseHeaders(context, options);
        return FormatProblem(context, "about:blank", errorResponse, options);
    }

    private static IResult FormatProblem(
        HttpContext context,
        string type,
        StandardErrorResponse errorResponse,
        ErrorResponseFormatterOptions options)
    {
        var detail = BuildDetailWithExtras(errorResponse, options);
        return string.IsNullOrWhiteSpace(options.MachineCode)
            ? ProblemDetailsHelpers.CreateProblem(
                context,
                type,
                errorResponse.StatusCode,
                errorResponse.Title,
                detail)
            : ProblemDetailsHelpers.CreateProblem(
                context,
                type,
                errorResponse.StatusCode,
                errorResponse.Title,
                detail,
                options.MachineCode!,
                options.Retryable,
                options.RetryAfterSeconds);
    }

    private static string[]? BuildGeoServicesDetails(HttpContext context, StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        var detailsList = new List<string>();

        // Always include the main detail
        if (!string.IsNullOrWhiteSpace(errorResponse.Detail))
        {
            detailsList.Add(errorResponse.Detail);
        }

        if (!string.IsNullOrWhiteSpace(options.MachineCode))
        {
            detailsList.Add($"Code: {options.MachineCode}");
        }

        // Include additional details if requested
        if (options.IncludeAdditionalDetails && errorResponse.AdditionalDetails is { Count: > 0 })
        {
            detailsList.AddRange(errorResponse.AdditionalDetails);
        }

        // Include debug info if requested
        if (options.IncludeDebugInfo && !string.IsNullOrWhiteSpace(errorResponse.DebugInfo))
        {
            detailsList.Add($"Debug: {errorResponse.DebugInfo}");
        }

        var metadata = BuildErrorMetadata(context);
        if (!string.IsNullOrWhiteSpace(metadata.CorrelationId))
        {
            detailsList.Add($"CorrelationId: {metadata.CorrelationId}");
        }

        detailsList.Add($"Timestamp: {metadata.Timestamp}");

        return detailsList.Count > 0 ? [.. detailsList] : null;
    }

    private static string BuildDetailWithExtras(StandardErrorResponse errorResponse, ErrorResponseFormatterOptions options)
    {
        var detailParts = new List<string>();

        if (!string.IsNullOrWhiteSpace(errorResponse.Detail))
        {
            detailParts.Add(errorResponse.Detail);
        }

        if (options.IncludeAdditionalDetails && errorResponse.AdditionalDetails is { Count: > 0 })
        {
            detailParts.AddRange(errorResponse.AdditionalDetails);
        }

        if (options.IncludeDebugInfo && !string.IsNullOrWhiteSpace(errorResponse.DebugInfo))
        {
            detailParts.Add($"Debug: {errorResponse.DebugInfo}");
        }

        return detailParts.Count > 0 ? JoinSentences(detailParts) : errorResponse.Title;
    }

    // Detail parts are often short titles without a full stop ("Invalid resolution"); end each part
    // before the next one so the joined text does not run two sentences together.
    private static string JoinSentences(List<string> parts)
    {
        for (var i = 0; i < parts.Count - 1; i++)
        {
            var part = parts[i].TrimEnd();
            parts[i] = part.Length == 0 || part[^1] is '.' or '!' or '?' or ':' or ';' ? part : part + ".";
        }

        return string.Join(" ", parts);
    }

    private const string AccessDeniedExceptionCode = "AccessDenied";

    private static bool IsAuthenticationFailure(StandardErrorResponse errorResponse)
        => errorResponse.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden;

    private static string MapWfsCode(StandardErrorResponse errorResponse)
    {
        if (errorResponse.StatusCode == StatusCodes.Status501NotImplemented)
        {
            return "OperationNotSupported";
        }

        if (errorResponse.StatusCode == StatusCodes.Status400BadRequest)
        {
            if (!string.IsNullOrWhiteSpace(errorResponse.Detail) &&
                errorResponse.Detail.Contains("missing", StringComparison.OrdinalIgnoreCase))
            {
                return "MissingParameterValue";
            }

            if (!string.IsNullOrWhiteSpace(errorResponse.Detail) &&
                errorResponse.Detail.Contains("version", StringComparison.OrdinalIgnoreCase))
            {
                return "VersionNegotiationFailed";
            }

            return "InvalidParameterValue";
        }

        return "NoApplicableCode";
    }

    private static string EscapeForXml(string value)
    {
        return OutputText.EscapeXml(value) ?? string.Empty;
    }

    private static void AddResponseHeaders(HttpContext context, ErrorResponseFormatterOptions options)
    {
        if (options.AdditionalHeaders is { Count: > 0 })
        {
            foreach (var header in options.AdditionalHeaders)
            {
                context.Response.Headers[header.Key] = header.Value;
            }
        }
    }

    private readonly record struct ErrorMetadata(string? CorrelationId, string Timestamp);

    private static ErrorMetadata BuildErrorMetadata(HttpContext context)
    {
        var correlationId = context.TraceIdentifier;
        var timestamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return new ErrorMetadata(correlationId, timestamp);
    }

    private static void TryRecordRecentError(HttpContext context, StandardErrorResponse errorResponse)
        => RecentErrorBufferRecordOverride?.Invoke(context, errorResponse);

    internal static void RecordErrorTelemetry(HttpContext context, int statusCode, int? httpStatusCode = null)
    {
        var path = context.Request.Path;
        var (serviceType, isGeoServices) = ClassifyServiceType(GeoServicesServiceRoutes.RoutingPath(context));
        HonuaTelemetry.RecordErrorEnvelope(serviceType, ResolveOperation(path), statusCode, isGeoServices, httpStatusCode ?? statusCode);
    }

    private static readonly FrozenSet<string> GeoServicesServiceTypes = new[]
    {
        "FeatureServer",
        "MapServer",
        "ImageServer",
        "VectorTileServer",
        "GPServer",
        "GeocodeServer",
        "GeometryServer",
        "NAServer",
        "SceneServer"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static (string ServiceType, bool IsGeoServices) ClassifyServiceType(PathString path)
    {
        if (ProtocolRequestClassifier.IsOData(path))
        {
            return ("OData", false);
        }

        if (ProtocolRequestClassifier.IsOgcServiceAlias(path))
        {
            return ("OGC-Service", false);
        }

        if (ProtocolRequestClassifier.IsOgc(path))
        {
            return ("OGC", false);
        }

        if (ProtocolRequestClassifier.IsWfs(path))
        {
            return ("WFS", false);
        }

        if (ProtocolRequestClassifier.IsWcs(path))
        {
            return ("WCS", false);
        }

        if (ProtocolRequestClassifier.IsAdmin(path))
        {
            return ("Admin", false);
        }

        if (ProtocolRequestClassifier.IsVectorTileRoute(path))
        {
            return ("VectorTileServer", false);
        }

        if (ProtocolRequestClassifier.IsGeoServices(path))
        {
            return (ExtractGeoServicesServiceType(path), true);
        }

        return ("Generic", false);
    }

    private static string ExtractGeoServicesServiceType(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return "GeoServices";
        }

        var span = value.AsSpan();
        var lookup = GeoServicesServiceTypes.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var range in span.Split('/'))
        {
            var segment = span[range];
            if (segment.IsEmpty)
            {
                continue;
            }

            if (lookup.TryGetValue(segment, out var match))
            {
                return match;
            }
        }

        return "GeoServices";
    }

    private static string ResolveOperation(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return "unknown";
        }

        var span = value.AsSpan().TrimEnd('/');
        if (span.IsEmpty)
        {
            return "unknown";
        }

        var lastSlash = span.LastIndexOf('/');
        var last = lastSlash >= 0 ? span[(lastSlash + 1)..] : span;
        if (last.IsEmpty)
        {
            return "unknown";
        }

        // Closed set: the last segment is caller-controlled (service and layer names), so only
        // known operation terminals become labels; everything else collapses to "unknown".
        return GeoServicesOperations.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(last, out var normalized)
            ? normalized
            : "unknown";
    }

    private static readonly FrozenDictionary<string, string> GeoServicesOperations = new[]
    {
        // FeatureServer / layer
        "query", "queryTopFeatures", "queryDateBins", "queryBins", "queryRelatedRecords",
        "queryAttachments", "queryDomains", "queryContingentValues", "queryAnalytic",
        "addFeatures", "updateFeatures", "deleteFeatures", "applyEdits", "calculate", "append",
        "validateSQL", "generateRenderer", "addAttachment", "updateAttachment", "deleteAttachments",
        "createReplica", "synchronizeReplica", "unRegisterReplica", "extractChanges",
        "uploadAssets", "queryAssets", "cleanupAssets", "hasAssets",

        // MapServer
        "export", "identify", "find", "legend", "queryLegends", "generateKml", "exportTiles",
        "estimateExportTilesSize", "htmlPopup", "dynamicLayer", "allLayersAndTables", "tilemap",

        // ImageServer
        "exportImage", "getSamples", "measure", "computeHistograms", "computeStatisticsHistograms",
        "computeClassStatistics", "computePixelLocation", "computeTiePoints", "calculateVolume",
        "queryBoundary", "rasterAttributeTable", "keyProperties", "rasterFunctionInfos",
        "multidimensionalInfo", "imageSupportData", "histograms", "statistics", "download",

        // GPServer / NAServer / GeocodeServer / generic
        "submitJob", "execute", "cancel", "solve", "solveClosestFacility", "solveServiceArea",
        "findAddressCandidates", "geocodeAddresses", "reverseGeocode", "suggest",
        "generate", "generateToken",
    }.ToFrozenDictionary(
        static op => op,
        static op => op.ToLowerInvariant(),
        StringComparer.OrdinalIgnoreCase);
}

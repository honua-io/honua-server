// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Shared.Services;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;

namespace Honua.Protocols.Ogc.Classic.Wfs20;

internal static partial class Wfs20DispatcherEndpoint
{
    internal const string ParsedXmlDocumentItemKey = "__honua_wfs20_parsed_xml_document";
    internal const string ParsedXmlQueriesItemKey = "__honua_wfs20_parsed_xml_queries";
    internal const string RequestParameterValuesItemKey = "__honua_wfs20_request_parameter_values";
    internal const long MaxXmlRequestBodyBytes = 1_048_576;
    private const string Wfs11Version = "1.1.0";
    private const string Wfs10Version = "1.0.0";

    private delegate Task<IResult> WfsOperationHandler(
        HttpContext context, WfsRequestParameters parameters,
        Wfs20Handler handler, ILogger logger);

    private sealed record WfsValidationError(string ExceptionCode, string? Locator, string Detail);

    private sealed class WfsRequestParameters(IQueryCollection query, Dictionary<string, string>? merged = null)
    {
        public bool Contains(params ReadOnlySpan<string> names)
        {
            foreach (var name in names)
            {
                if (merged?.ContainsKey(name) ?? query.ContainsKey(name))
                {
                    return true;
                }
            }

            return false;
        }

        public string? Get(params ReadOnlySpan<string> names)
        {
            foreach (var name in names)
            {
                var value = merged is null ? FirstValue(name) : merged.GetValueOrDefault(name);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }

            return null;
        }

        private string? FirstValue(string name) =>
            query.TryGetValue(name, out var values) && values.Count > 0 ? values[0]?.Trim() : null;
    }

    private static readonly Dictionary<string, WfsOperationHandler> _operationHandlers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["GetCapabilities"] = HandleGetCapabilities,
            ["DescribeFeatureType"] = HandleDescribeFeatureType,
            ["GetFeature"] = HandleGetFeature,
            ["GetPropertyValue"] = HandleGetPropertyValue,
            ["Transaction"] = HandleTransaction,
            ["ListStoredQueries"] = HandleListStoredQueries,
            ["DescribeStoredQueries"] = HandleDescribeStoredQueries,
            ["CreateStoredQuery"] = HandleCreateStoredQuery,
            ["DropStoredQuery"] = HandleDropStoredQuery,
        };

    internal static readonly IReadOnlySet<string> ImplementedOperations =
        new HashSet<string>(_operationHandlers.Keys, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> HeadRejectedKvpOperations =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Transaction",
            "CreateStoredQuery",
            "DropStoredQuery",
        };

    private static readonly string[] SupportedHttpMethods = new[] { "GET", "POST" };
    private static readonly string CapabilitiesUtf8ContentType = PooledUtf8ContentResult.WithUtf8Charset("application/xml");

    internal static IEndpointRouteBuilder MapWfs20DispatcherEndpoint(this IEndpointRouteBuilder endpoints)
    {
        // Single WFS endpoint that dispatches based on request parameter.
        //
        // Opt the WFS endpoint out of output caching. The global base output-cache policy caches
        // anonymous GET responses, but every WFS data operation (GetFeature, GetPropertyValue, and
        // the GetFeatureById stored query) must reflect committed WFS-T Insert/Update/Replace/Delete
        // immediately: the WFS 2.0 ETS transaction tests delete or replace a feature and then read it
        // back via GetFeatureById, and a cached pre-mutation response makes the feature still appear
        // present (DeleteTests) or omit the replaced property (ReplaceTests). GetCapabilities is the
        // cheapest operation here and regenerates from the already-cached catalog. Its content
        // also depends on credentials, so the dispatcher prevents client storage for every caller.
        // Mirrors the WMTS and WCS classic endpoints, which opt out the same way.
        endpoints.MapMethods("/wfs", SupportedHttpMethods, HandleWfsRequest)
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithMetadata(new HeadRequestRejectedEndpointMetadata(SupportedHttpMethods, ShouldRejectHead))
            .WithDisplayName("WFS 2.0 Service")
            .WithName("Wfs20Service")
            .WithSummary("OGC Web Feature Service 2.0")
            .WithDescription("Handles all WFS 2.0 operations: GetCapabilities, DescribeFeatureType, GetFeature, GetPropertyValue, Transaction, ListStoredQueries, DescribeStoredQueries, CreateStoredQuery, DropStoredQuery")
            .WithTags("WFS 2.0", "OGC")
            .CacheOutput(policy => policy.NoCache())
            .Produces<object>(200, "application/xml")
            .Produces<ExceptionReport>(400, "application/xml")
            .Produces(404)
            .Produces(405);

        return endpoints;
    }

    private static bool ShouldRejectHead(HttpContext context)
    {
        var operation = context.Request.Query[Wfs20Utilities.ParameterNames.Request]
            .FirstOrDefault()
            ?.Trim();
        return operation is not null && HeadRejectedKvpOperations.Contains(operation);
    }

    internal static async Task<IResult> HandleWfsRequest(
        HttpContext context,
        Wfs20Handler handler,
        ILogger<Wfs20Endpoints.Wfs20EndpointsLog> logger)
    {
        // Discovery and data representations depend on the caller's credentials even
        // when anonymous. Client caches must not reuse an anonymous document after
        // the user signs in; disabling server output caching alone does not prevent it.
        AuthenticationResponseCachePolicy.PreventStorage(context);
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            WfsRequestParameters parameters;
            try
            {
                parameters = await ReadRequestParametersAsync(context, cancellationToken);
            }
            catch (ArgumentException ex)
            {
                Wfs20DispatcherLog.TypeNamesRefused(logger, ex);
                return CreateRefusedTypeNamesResult(context, ex.Message);
            }

            var requestParam = parameters.Get(Wfs20Utilities.ParameterNames.Request);
            RecordOperationForTelemetry(context, requestParam);
            if (string.IsNullOrEmpty(requestParam))
            {
                var malformedLegacyVersion = GetLegacyVersionForMalformedRequest(parameters);
                if (malformedLegacyVersion is not null)
                {
                    return Wfs20Handler.CreateLegacyWfsException(
                        malformedLegacyVersion,
                        "MissingParameterValue",
                        "Missing required 'request' parameter. Supported operations: GetCapabilities, DescribeFeatureType, GetFeature.",
                        "request");
                }

                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "MissingParameterValue",
                    "Missing required 'request' parameter. Supported operations: GetCapabilities, DescribeFeatureType, GetFeature, GetPropertyValue, Transaction, ListStoredQueries, DescribeStoredQueries, CreateStoredQuery, DropStoredQuery",
                    "request");
            }

            var legacyVersion = SelectLegacyWfsVersion(parameters, requestParam);
            if (legacyVersion is not null)
            {
                return await HandleLegacyWfsRequest(context, parameters, handler, logger, requestParam, legacyVersion)
                    .ConfigureAwait(false);
            }

            // Dispatch via the handler dictionary (single source of truth for implemented operations).
            if (_operationHandlers.TryGetValue(requestParam, out var operationHandler))
            {
                return await operationHandler(context, parameters, handler, logger);
            }

            return Wfs20ErrorResults.CreateNotImplemented(
                context,
                "OperationNotSupported",
                $"Unsupported operation '{requestParam}'. Supported operations: GetCapabilities, DescribeFeatureType, GetFeature, GetPropertyValue, Transaction, ListStoredQueries, DescribeStoredQueries, CreateStoredQuery, DropStoredQuery",
                "request");
        }
        catch (InvalidDataException ex)
        {
            Wfs20DispatcherLog.InvalidXmlRequestBody(logger, ex);
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                "Invalid WFS XML request body.",
                "request");
        }
        catch (RequestBodyTooLargeException ex)
        {
            return StandardErrorHelpers.CreatePayloadTooLarge(context, ex.Message);
        }
        catch (ResourceAccessDeniedException)
        {
            return Wfs20Handler.CreateRefusedTypeResult(context);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.WfsRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process WFS request");
        }
    }

    private static void RecordOperationForTelemetry(HttpContext context, string? operation)
    {
        if (!string.IsNullOrWhiteSpace(operation))
        {
            context.Items[RequestTelemetryClassifier.OperationItemKey] =
                operation.AsSpan().Trim().Length > 32
                    ? "wfs.unsupported"
                    : RequestTelemetryClassifier.ResolveBoundedOgcOperation("wfs", operation);
        }
    }

    private static IResult CreateRefusedTypeNamesResult(HttpContext context, string message)
        => ResolveLegacyVersionForEarlyError(context) is { } legacyVersion
            ? Wfs20Handler.CreateLegacyWfsException(legacyVersion, "InvalidParameterValue", message, "typeName")
            : Wfs20ErrorResults.CreateBadRequest(context, "InvalidParameterValue", message, "typeNames");

    private static async Task<IResult> HandleLegacyWfsRequest(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger,
        string requestParam,
        string version)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var validationError = ValidateLegacyRequestParameters(parameters, requestParam, version);
        if (validationError is not null)
        {
            return Wfs20Handler.CreateLegacyWfsException(
                version,
                validationError.ExceptionCode,
                validationError.Detail,
                validationError.Locator);
        }

        if (Wfs20Utilities.AcceptHeaderExplicitlyRejectsXml(context.Request))
        {
            return Results.StatusCode(StatusCodes.Status406NotAcceptable);
        }

        try
        {
            if (IsLegacyWfsVersion(version) &&
                string.Equals(requestParam, Wfs20Utilities.Operations.Transaction, StringComparison.OrdinalIgnoreCase))
            {
                context.Items[StandardErrorResponseFormatter.WfsRequestVersionItemKey] = version;
                var unsupported = ValidateUnsupportedTransactionParameters(parameters);
                if (unsupported is not null)
                {
                    return Wfs20Handler.CreateLegacyWfsException(version, unsupported.ExceptionCode, unsupported.Detail, unsupported.Locator);
                }

                return await handler.HandleTransactionAsync(context, cancellationToken).ConfigureAwait(false);
            }

            if (string.Equals(requestParam, Wfs20Utilities.Operations.GetCapabilities, StringComparison.OrdinalIgnoreCase))
            {
                var baseUrl = BaseUrlResolver.GetBaseUrl(context);
                var xml = await handler.HandleLegacyGetCapabilitiesAsync(context, version, baseUrl, cancellationToken)
                    .ConfigureAwait(false);
                return Results.Content(xml, "application/xml", Encoding.UTF8);
            }

            if (string.Equals(requestParam, Wfs20Utilities.Operations.DescribeFeatureType, StringComparison.OrdinalIgnoreCase))
            {
                var typeNames = parameters.Get(
                    Wfs20Utilities.ParameterNames.TypeNames,
                    Wfs20Utilities.ParameterNames.TypeName);
                var outputFormat = parameters.Get(Wfs20Utilities.ParameterNames.OutputFormat);
                if (!IsLegacyDescribeFeatureTypeOutputFormat(outputFormat))
                {
                    return Wfs20Handler.CreateLegacyWfsException(
                        version,
                        "InvalidParameterValue",
                        $"Unsupported output format '{outputFormat}'. DescribeFeatureType requires XML output.",
                        "outputFormat");
                }

                var schema = await handler.HandleLegacyDescribeFeatureTypeAsync(context, version, typeNames, cancellationToken)
                    .ConfigureAwait(false);
                return Results.Content(schema, "text/xml", Encoding.UTF8);
            }

            if (string.Equals(requestParam, Wfs20Utilities.Operations.GetFeature, StringComparison.OrdinalIgnoreCase))
            {
                var typeNames = parameters.Get(
                    Wfs20Utilities.ParameterNames.TypeNames,
                    Wfs20Utilities.ParameterNames.TypeName);
                var outputFormat = parameters.Get(Wfs20Utilities.ParameterNames.OutputFormat);
                var maxFeatures = parameters.Get(
                    Wfs20Utilities.ParameterNames.MaxFeatures,
                    Wfs20Utilities.ParameterNames.Count);
                var sortBy = parameters.Get(Wfs20Utilities.ParameterNames.SortBy);
                var bbox = parameters.Get(Wfs20Utilities.ParameterNames.BBox);
                var filter = parameters.Get(Wfs20Utilities.ParameterNames.Filter);
                var featureId = parameters.Get(
                    Wfs20Utilities.ParameterNames.FeatureId,
                    Wfs20Utilities.ParameterNames.ResourceId);
                var propertyName = parameters.Get(Wfs20Utilities.ParameterNames.PropertyName);
                var srsName = parameters.Get(
                    Wfs20Utilities.ParameterNames.SrsName,
                    Wfs20Utilities.ParameterNames.Srs);
                var resultType = parameters.Get(Wfs20Utilities.ParameterNames.ResultType);

                return await handler.HandleLegacyGetFeatureAsync(
                    context,
                    version,
                    typeNames,
                    outputFormat,
                    maxFeatures,
                    sortBy,
                    bbox,
                    filter,
                    featureId,
                    propertyName,
                    srsName,
                    resultType,
                    cancellationToken).ConfigureAwait(false);
            }

            return Wfs20Handler.CreateLegacyWfsException(
                version,
                "OperationNotSupported",
                $"Unsupported WFS {version} operation '{requestParam}'. Supported operations: GetCapabilities, DescribeFeatureType, GetFeature.",
                "request",
                StatusCodes.Status501NotImplemented);
        }
        catch (ArgumentException ex)
        {
            Wfs20DispatcherLog.DescribeFeatureTypeValidationFailed(logger, ex);
            return Wfs20Handler.CreateLegacyWfsException(version, "InvalidParameterValue", ex.Message, "typeName");
        }
        catch (Wfs20Handler.WfsQueryException ex)
        {
            Wfs20DispatcherLog.DescribeFeatureTypeValidationFailed(logger, ex);
            return Wfs20Handler.CreateLegacyWfsException(version, ex.ExceptionCode, ex.Message, ex.Locator);
        }
        catch (ResourceAccessDeniedException)
        {
            return Wfs20Handler.CreateLegacyRefusedTypeResult(version);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.WfsRequestFailed(logger, ex);
            return Wfs20Handler.CreateLegacyWfsFailure(version, ex, "Failed to process WFS request.");
        }
    }

    private static async Task<IResult> HandleGetCapabilities(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var validationError = ValidateCapabilitiesRequestParameters(parameters);

        if (validationError is not null)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                validationError.ExceptionCode,
                validationError.Detail,
                validationError.Locator);
        }

        // Parse accepted versions
        var acceptVersions = parameters.Get(Wfs20Utilities.ParameterNames.AcceptVersions);
        if (!string.IsNullOrEmpty(acceptVersions))
        {
            var acceptedVersions = acceptVersions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (acceptedVersions.Length > 0 && !acceptedVersions.Contains(Wfs20Utilities.Version, StringComparer.OrdinalIgnoreCase))
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "VersionNegotiationFailed",
                    $"Unsupported version. This service supports only version {Wfs20Utilities.Version}");
            }
        }

        var acceptFormats = parameters.Get(Wfs20Utilities.ParameterNames.AcceptFormats);
        if (!string.IsNullOrWhiteSpace(acceptFormats))
        {
            var acceptedFormats = acceptFormats.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (acceptedFormats.Length > 0 &&
                !acceptedFormats.Any(Wfs20Utilities.IsXmlCapabilitiesFormat))
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "InvalidParameterValue",
                    "GetCapabilities supports only application/xml.",
                    "acceptFormats");
            }
        }

        // GetCapabilities is inherently XML-only. Tolerate catch-all Accept
        // headers, but honor an explicit rejection of XML (e.g. `q=0` on
        // application/xml): there is no non-XML representation to fall back on,
        // so surface 406 Not Acceptable per RFC 9110.
        if (Wfs20Utilities.AcceptHeaderExplicitlyRejectsXml(context.Request))
        {
            return Results.StatusCode(StatusCodes.Status406NotAcceptable);
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var sections = parameters.Get(Wfs20Utilities.ParameterNames.Sections);
        if (!Wfs20Utilities.TryParseSections(sections, out var requestedSections, out var sectionsError))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                sectionsError!,
                "sections");
        }

        var updateSequence = parameters.Get(Wfs20Utilities.ParameterNames.UpdateSequence);
        return await handler.HandleGetCapabilitiesResultAsync(
            context,
            new WfsCapabilitiesRequest(requestedSections, baseUrl, updateSequence)).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleDescribeFeatureType(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            var validationError = ValidateOperationRequestParameters(parameters);

            if (validationError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    validationError.ExceptionCode,
                    validationError.Detail,
                    validationError.Locator);
            }

            var typeNames = parameters.Get(
                Wfs20Utilities.ParameterNames.TypeNames,
                Wfs20Utilities.ParameterNames.TypeName);
            var outputFormat = parameters.Get(Wfs20Utilities.ParameterNames.OutputFormat);

            // Validate output format
            var normalizedFormat = Wfs20Utilities.OutputFormats.NormalizeOutputFormat(outputFormat);
            if (!string.Equals(normalizedFormat, "application/xml", StringComparison.OrdinalIgnoreCase) &&
                !normalizedFormat.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "InvalidParameterValue",
                    $"Unsupported output format '{outputFormat}'. DescribeFeatureType requires XML-based formats.",
                    "outputFormat");
            }

            // DescribeFeatureType's outputFormat check above already enforces an
            // XML-compatible format. Tolerate catch-all Accept headers, but
            // honor an explicit rejection of XML (e.g. `q=0` on
            // application/xml): there is no non-XML representation to fall back
            // on, so surface 406 Not Acceptable per RFC 9110.
            if (Wfs20Utilities.AcceptHeaderExplicitlyRejectsXml(context.Request))
            {
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
            }

            // Handle the request
            var schema = await handler.HandleDescribeFeatureTypeAsync(
                context, typeNames, outputFormat, cancellationToken);

            return Results.Content(schema, "application/xml", System.Text.Encoding.UTF8);
        }
        catch (ArgumentException ex)
        {
            Wfs20DispatcherLog.DescribeFeatureTypeValidationFailed(logger, ex);
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                ex.Message,
                "typeNames");
        }
        catch (Wfs20Handler.WfsQueryException ex)
        {
            Wfs20DispatcherLog.DescribeFeatureTypeValidationFailed(logger, ex);
            return Wfs20ErrorResults.CreateBadRequest(context, ex.ExceptionCode, ex.Message, ex.Locator);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or ResourceAccessDeniedException))
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.DescribeFeatureTypeRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process DescribeFeatureType request");
        }
    }

    private static async Task<IResult> HandleGetFeature(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            var validationError = ValidateOperationRequestParameters(parameters)
                ?? ValidateResolveParameter(parameters)
                ?? ValidateXmlQueries(parameters, context);

            if (validationError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    validationError.ExceptionCode,
                    validationError.Detail,
                    validationError.Locator);
            }

            var typeNames = parameters.Get(
                Wfs20Utilities.ParameterNames.TypeNames,
                Wfs20Utilities.ParameterNames.TypeName);
            var outputFormat = parameters.Get(Wfs20Utilities.ParameterNames.OutputFormat);
            var count = parameters.Get(
                Wfs20Utilities.ParameterNames.Count,
                Wfs20Utilities.ParameterNames.MaxFeatures);
            var startIndex = parameters.Get(Wfs20Utilities.ParameterNames.StartIndex);
            var sortBy = parameters.Get(Wfs20Utilities.ParameterNames.SortBy);
            var bbox = parameters.Get(Wfs20Utilities.ParameterNames.BBox);
            var filter = parameters.Get(Wfs20Utilities.ParameterNames.Filter);
            var resourceId = parameters.Get(
                Wfs20Utilities.ParameterNames.ResourceId,
                Wfs20Utilities.ParameterNames.FeatureId);
            var storedQueryId = parameters.Get(Wfs20Utilities.ParameterNames.StoredQueryId);
            var propertyName = parameters.Get(Wfs20Utilities.ParameterNames.PropertyName);
            var srsName = parameters.Get(
                Wfs20Utilities.ParameterNames.SrsName,
                Wfs20Utilities.ParameterNames.Srs);
            var resultType = parameters.Get(Wfs20Utilities.ParameterNames.ResultType);

            if (!string.IsNullOrWhiteSpace(storedQueryId))
            {
                var storedQueryFeatureId = GetStoredQueryParameter(
                    context,
                    parameters,
                    Wfs20Utilities.ParameterNames.Id,
                    "id");
                var storedQueryTypeName = GetStoredQueryParameter(
                    context,
                    parameters,
                    Wfs20Utilities.ParameterNames.TypeNames,
                    Wfs20Utilities.ParameterNames.TypeName);

                return await handler.HandleStoredQueryGetFeatureAsync(
                    context,
                    storedQueryId,
                    storedQueryFeatureId,
                    storedQueryTypeName,
                    outputFormat,
                    count,
                    startIndex,
                    sortBy,
                    bbox,
                    resourceId,
                    propertyName,
                    srsName,
                    resultType,
                    cancellationToken);
            }

            // Handle the request
            return await handler.HandleGetFeatureAsync(
                context, typeNames, outputFormat, count, startIndex, sortBy, bbox, filter, resourceId, propertyName, srsName, resultType,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or ResourceAccessDeniedException))
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.GetFeatureRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process GetFeature request");
        }
    }

    private static async Task<IResult> HandleGetPropertyValue(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            var validationError = ValidateOperationRequestParameters(parameters);

            if (validationError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    validationError.ExceptionCode,
                    validationError.Detail,
                    validationError.Locator);
            }

            var resolveError = ValidateResolveParameter(parameters);
            if (resolveError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    resolveError.ExceptionCode,
                    resolveError.Detail,
                    resolveError.Locator);
            }

            var typeNames = parameters.Get(
                Wfs20Utilities.ParameterNames.TypeNames,
                Wfs20Utilities.ParameterNames.TypeName);
            var outputFormat = parameters.Get(Wfs20Utilities.ParameterNames.OutputFormat);
            var valueReference = parameters.Get(
                Wfs20Utilities.ParameterNames.ValueReference,
                Wfs20Utilities.ParameterNames.PropertyName);
            var valueReferenceSpecified = parameters.Contains(
                Wfs20Utilities.ParameterNames.ValueReference,
                Wfs20Utilities.ParameterNames.PropertyName);
            var count = parameters.Get(
                Wfs20Utilities.ParameterNames.Count,
                Wfs20Utilities.ParameterNames.MaxFeatures);
            var startIndex = parameters.Get(Wfs20Utilities.ParameterNames.StartIndex);
            var bbox = parameters.Get(Wfs20Utilities.ParameterNames.BBox);
            var filter = parameters.Get(Wfs20Utilities.ParameterNames.Filter);
            var resourceId = parameters.Get(
                Wfs20Utilities.ParameterNames.ResourceId,
                Wfs20Utilities.ParameterNames.FeatureId);
            var srsName = parameters.Get(
                Wfs20Utilities.ParameterNames.SrsName,
                Wfs20Utilities.ParameterNames.Srs);
            var sortBy = parameters.Get(Wfs20Utilities.ParameterNames.SortBy);
            var resultType = parameters.Get(Wfs20Utilities.ParameterNames.ResultType);
            if (!string.IsNullOrWhiteSpace(parameters.Get(Wfs20Utilities.ParameterNames.StoredQueryId)))
            {
                return await DispatchStoredQueryGetPropertyValueAsync(context, (parameters, handler), cancellationToken);
            }

            // Handle the request
            return await handler.HandleGetPropertyValueAsync(
                context, typeNames, valueReference, valueReferenceSpecified, outputFormat, count, startIndex, bbox, filter, resourceId, srsName,
                sortBy, resultType, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or ResourceAccessDeniedException))
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.GetPropertyValueRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process GetPropertyValue request");
        }
    }

    private static Task<IResult> DispatchStoredQueryGetPropertyValueAsync(
        HttpContext context,
        (WfsRequestParameters Parameters, Wfs20Handler Handler) dispatch,
        CancellationToken cancellationToken)
    {
        var parameters = dispatch.Parameters;
        var request = new StoredQueryGetPropertyValueRequest
        {
            StoredQueryId = parameters.Get(Wfs20Utilities.ParameterNames.StoredQueryId)!,
            FeatureId = GetStoredQueryParameter(context, parameters, Wfs20Utilities.ParameterNames.Id, "id"),
            TypeNames = GetStoredQueryParameter(context, parameters, Wfs20Utilities.ParameterNames.TypeNames, Wfs20Utilities.ParameterNames.TypeName),
            ValueReference = parameters.Get(Wfs20Utilities.ParameterNames.ValueReference, Wfs20Utilities.ParameterNames.PropertyName),
            ValueReferenceSpecified = parameters.Contains(Wfs20Utilities.ParameterNames.ValueReference, Wfs20Utilities.ParameterNames.PropertyName),
            OutputFormat = parameters.Get(Wfs20Utilities.ParameterNames.OutputFormat),
            Count = parameters.Get(Wfs20Utilities.ParameterNames.Count, Wfs20Utilities.ParameterNames.MaxFeatures),
            StartIndex = parameters.Get(Wfs20Utilities.ParameterNames.StartIndex),
            Bbox = parameters.Get(Wfs20Utilities.ParameterNames.BBox),
            ResourceId = parameters.Get(Wfs20Utilities.ParameterNames.ResourceId, Wfs20Utilities.ParameterNames.FeatureId),
            SrsName = parameters.Get(Wfs20Utilities.ParameterNames.SrsName, Wfs20Utilities.ParameterNames.Srs),
            SortBy = parameters.Get(Wfs20Utilities.ParameterNames.SortBy),
            ResultType = parameters.Get(Wfs20Utilities.ParameterNames.ResultType)
        };
        return dispatch.Handler.HandleStoredQueryGetPropertyValueAsync(context, request, cancellationToken);
    }

    private static async Task<IResult> HandleTransaction(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            var validationError = ValidateOperationRequestParameters(parameters);

            if (validationError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    validationError.ExceptionCode,
                    validationError.Detail,
                    validationError.Locator);
            }

            var unsupportedTransactionParameter = ValidateUnsupportedTransactionParameters(parameters);
            if (unsupportedTransactionParameter is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    unsupportedTransactionParameter.ExceptionCode,
                    unsupportedTransactionParameter.Detail,
                    unsupportedTransactionParameter.Locator);
            }

            if (Wfs20Utilities.AcceptHeaderExplicitlyRejectsXml(context.Request))
            {
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
            }

            return await handler.HandleTransactionAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or ResourceAccessDeniedException))
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.TransactionRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process Transaction request");
        }
    }

    private static async Task<IResult> HandleListStoredQueries(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            var validationError = ValidateOperationRequestParameters(parameters);

            if (validationError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    validationError.ExceptionCode,
                    validationError.Detail,
                    validationError.Locator);
            }

            if (Wfs20Utilities.AcceptHeaderExplicitlyRejectsXml(context.Request))
            {
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
            }

            return await handler.HandleListStoredQueriesAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.ListStoredQueriesRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process ListStoredQueries request");
        }
    }

    private static async Task<IResult> HandleDescribeStoredQueries(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            var validationError = ValidateOperationRequestParameters(parameters);

            if (validationError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    validationError.ExceptionCode,
                    validationError.Detail,
                    validationError.Locator);
            }

            if (Wfs20Utilities.AcceptHeaderExplicitlyRejectsXml(context.Request))
            {
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
            }

            var storedQueryIds = parameters.Get(Wfs20Utilities.ParameterNames.StoredQueryId);
            return await handler.HandleDescribeStoredQueriesAsync(context, storedQueryIds, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.DescribeStoredQueriesRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process DescribeStoredQueries request");
        }
    }

    private static async Task<IResult> HandleCreateStoredQuery(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            var editorError = Wfs20Handler.RequireStoredQueryEditor(context);
            if (editorError is not null)
            {
                return editorError;
            }

            var validationError = ValidateOperationRequestParameters(parameters);

            if (validationError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    validationError.ExceptionCode,
                    validationError.Detail,
                    validationError.Locator);
            }

            if (Wfs20Utilities.AcceptHeaderExplicitlyRejectsXml(context.Request))
            {
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
            }

            return await Wfs20Handler.HandleCreateStoredQueryAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.WfsRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process CreateStoredQuery request");
        }
    }

    private static async Task<IResult> HandleDropStoredQuery(
        HttpContext context,
        WfsRequestParameters parameters,
        Wfs20Handler handler,
        ILogger logger)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        try
        {
            var editorError = Wfs20Handler.RequireStoredQueryEditor(context);
            if (editorError is not null)
            {
                return editorError;
            }

            var validationError = ValidateOperationRequestParameters(parameters);

            if (validationError is not null)
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    validationError.ExceptionCode,
                    validationError.Detail,
                    validationError.Locator);
            }

            if (Wfs20Utilities.AcceptHeaderExplicitlyRejectsXml(context.Request))
            {
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
            }

            if (ValidateDropStoredQueryXmlRoot(context) is { } rootError)
            {
                return rootError;
            }

            var storedQueryId = parameters.Get(Wfs20Utilities.ParameterNames.StoredQueryId);
            return await Wfs20Handler.HandleDropStoredQueryAsync(context, storedQueryId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: outermost per-operation dispatcher boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20DispatcherLog.WfsRequestFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process DropStoredQuery request");
        }
    }

    private static WfsValidationError? ValidateCapabilitiesRequestParameters(WfsRequestParameters parameters)
    {
        var service = parameters.Get(Wfs20Utilities.ParameterNames.Service);
        if (string.IsNullOrWhiteSpace(service))
        {
            return new WfsValidationError(
                "MissingParameterValue",
                "service",
                "Missing required 'service' parameter.");
        }

        if (!string.Equals(service, Wfs20Utilities.ServiceType, StringComparison.OrdinalIgnoreCase))
        {
            return new WfsValidationError(
                "InvalidParameterValue",
                "service",
                $"Invalid service parameter. Expected '{Wfs20Utilities.ServiceType}', got '{service}'.");
        }

        var version = parameters.Get(Wfs20Utilities.ParameterNames.Version);
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        if (!string.Equals(version, Wfs20Utilities.Version, StringComparison.OrdinalIgnoreCase))
        {
            return new WfsValidationError(
                "VersionNegotiationFailed",
                null,
                $"Unsupported version. Expected '{Wfs20Utilities.Version}', got '{version}'.");
        }

        return null;
    }

    private static WfsValidationError? ValidateLegacyRequestParameters(
        WfsRequestParameters parameters,
        string requestParam,
        string version)
    {
        var service = parameters.Get(Wfs20Utilities.ParameterNames.Service);
        if (string.IsNullOrWhiteSpace(service))
        {
            return new WfsValidationError(
                "MissingParameterValue",
                "service",
                "Missing required 'service' parameter.");
        }

        if (!string.IsNullOrWhiteSpace(service) &&
            !string.Equals(service, Wfs20Utilities.ServiceType, StringComparison.OrdinalIgnoreCase))
        {
            return new WfsValidationError(
                "InvalidParameterValue",
                "service",
                $"Invalid service parameter. Expected '{Wfs20Utilities.ServiceType}', got '{service}'.");
        }

        var requestedVersion = parameters.Get(Wfs20Utilities.ParameterNames.Version);
        if (string.IsNullOrWhiteSpace(requestedVersion) &&
            !string.Equals(requestParam, Wfs20Utilities.Operations.GetCapabilities, StringComparison.OrdinalIgnoreCase))
        {
            return new WfsValidationError(
                "MissingParameterValue",
                "version",
                "Missing required 'version' parameter.");
        }

        if (!string.IsNullOrWhiteSpace(requestedVersion) &&
            !string.Equals(requestedVersion, version, StringComparison.OrdinalIgnoreCase))
        {
            var isGetCapabilities = string.Equals(requestParam, Wfs20Utilities.Operations.GetCapabilities, StringComparison.OrdinalIgnoreCase);
            return new WfsValidationError(
                isGetCapabilities ? "VersionNegotiationFailed" : "InvalidParameterValue",
                isGetCapabilities ? null : "version",
                $"Unsupported version. Expected '{version}', got '{requestedVersion}'.");
        }

        return null;
    }

    private static string? ResolveLegacyVersionForEarlyError(HttpContext context)
    {
        if (context.Items.TryGetValue(RequestParameterValuesItemKey, out var raw) &&
            raw is IReadOnlyDictionary<string, string> values &&
            values.TryGetValue(Wfs20Utilities.ParameterNames.Version, out var parsedVersion) &&
            IsLegacyWfsVersion(parsedVersion))
        {
            return parsedVersion.Trim();
        }

        var queryVersion = Wfs20Utilities.GetQueryValue(context.Request.Query, Wfs20Utilities.ParameterNames.Version);
        return IsLegacyWfsVersion(queryVersion) ? queryVersion!.Trim() : null;
    }

    private static string? GetLegacyVersionForMalformedRequest(WfsRequestParameters parameters)
    {
        var version = parameters.Get(Wfs20Utilities.ParameterNames.Version);
        return IsLegacyWfsVersion(version) ? version!.Trim() : null;
    }

    private static string? SelectLegacyWfsVersion(WfsRequestParameters parameters, string requestParam)
    {
        var version = parameters.Get(Wfs20Utilities.ParameterNames.Version);
        if (IsLegacyWfsVersion(version))
        {
            return version!.Trim();
        }

        if (!string.Equals(requestParam, Wfs20Utilities.Operations.GetCapabilities, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var acceptVersions = parameters.Get(Wfs20Utilities.ParameterNames.AcceptVersions);
        if (string.IsNullOrWhiteSpace(acceptVersions))
        {
            return null;
        }

        var acceptedVersions = acceptVersions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var acceptedVersion in acceptedVersions)
        {
            if (string.Equals(acceptedVersion, Wfs20Utilities.Version, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (string.Equals(acceptedVersion, Wfs11Version, StringComparison.OrdinalIgnoreCase))
            {
                return Wfs11Version;
            }

            if (string.Equals(acceptedVersion, Wfs10Version, StringComparison.OrdinalIgnoreCase))
            {
                return Wfs10Version;
            }
        }

        return null;
    }

    private static bool IsLegacyWfsVersion(string? version)
        => string.Equals(version, Wfs11Version, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(version, Wfs10Version, StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacyDescribeFeatureTypeOutputFormat(string? outputFormat)
    {
        if (string.IsNullOrWhiteSpace(outputFormat))
        {
            return true;
        }

        return outputFormat.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
               outputFormat.Contains("gml", StringComparison.OrdinalIgnoreCase);
    }

    private static WfsValidationError? ValidateOperationRequestParameters(WfsRequestParameters parameters)
    {
        var service = parameters.Get(Wfs20Utilities.ParameterNames.Service);
        if (string.IsNullOrWhiteSpace(service))
        {
            return new WfsValidationError(
                "MissingParameterValue",
                "service",
                "Missing required 'service' parameter.");
        }

        if (!string.Equals(service, Wfs20Utilities.ServiceType, StringComparison.OrdinalIgnoreCase))
        {
            return new WfsValidationError(
                "InvalidParameterValue",
                "service",
                $"Invalid service parameter. Expected '{Wfs20Utilities.ServiceType}', got '{service}'.");
        }

        var version = parameters.Get(Wfs20Utilities.ParameterNames.Version);
        if (string.IsNullOrWhiteSpace(version))
        {
            return new WfsValidationError(
                "MissingParameterValue",
                "version",
                "Missing required 'version' parameter.");
        }

        if (!string.Equals(version, Wfs20Utilities.Version, StringComparison.OrdinalIgnoreCase))
        {
            return new WfsValidationError(
                "InvalidParameterValue",
                "version",
                $"Unsupported version. Expected '{Wfs20Utilities.Version}', got '{version}'.");
        }

        return null;
    }

    private static WfsValidationError? ValidateResolveParameter(WfsRequestParameters parameters)
    {
        var resolve = parameters.Get(Wfs20Utilities.ParameterNames.Resolve);
        if (string.IsNullOrWhiteSpace(resolve) ||
            string.Equals(resolve, "none", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(resolve, "local", StringComparison.OrdinalIgnoreCase))
        {
            if (parameters.Contains(Wfs20Utilities.ParameterNames.ResolveDepth))
            {
                return new WfsValidationError(
                    "InvalidParameterValue",
                    "resolveDepth",
                    "resolveDepth is only valid for remote resolve modes, which are not supported by this WFS endpoint.");
            }

            if (parameters.Contains(Wfs20Utilities.ParameterNames.ResolveTimeout))
            {
                return new WfsValidationError(
                    "InvalidParameterValue",
                    "resolveTimeout",
                    "resolveTimeout is only valid for remote resolve modes, which are not supported by this WFS endpoint.");
            }

            return null;
        }

        return new WfsValidationError(
            "InvalidParameterValue",
            "resolve",
            "Only resolve=none and resolve=local are supported by this WFS endpoint.");
    }

    private static WfsValidationError? ValidateXmlQueries(WfsRequestParameters parameters, HttpContext context)
    {
        if (!TryGetParsedXmlQueries(context, out var queries))
        {
            return null;
        }

        var missingTypeNames = queries.Any(query =>
            string.IsNullOrWhiteSpace(query.TypeNames) &&
            !parameters.Contains(Wfs20Utilities.ParameterNames.StoredQueryId));

        if (missingTypeNames)
        {
            return new WfsValidationError(
                "MissingParameterValue",
                "typeNames",
                "Each WFS XML Query element must include a typeNames attribute.");
        }

        return null;
    }

    private static WfsValidationError? ValidateUnsupportedTransactionParameters(WfsRequestParameters parameters)
    {
        if (parameters.Contains(Wfs20Utilities.ParameterNames.LockId))
        {
            return new WfsValidationError(
                "InvalidParameterValue",
                "lockId",
                "LOCKID is not supported because this WFS endpoint does not implement LockFeature.");
        }

        if (parameters.Contains(Wfs20Utilities.ParameterNames.ReleaseAction))
        {
            return new WfsValidationError(
                "InvalidParameterValue",
                "releaseAction",
                "releaseAction is not supported because this WFS endpoint does not implement LockFeature.");
        }

        if (parameters.Get(Wfs20Utilities.ParameterNames.CqlFilter) is not null)
        {
            return new WfsValidationError(
                "InvalidParameterValue",
                "cql_filter",
                "CQL_FILTER does not apply to Transaction. Select features with the Filter of each Update, Replace or Delete.");
        }

        if (parameters.Get(Wfs20Utilities.ParameterNames.ViewParams) is not null)
        {
            return new WfsValidationError(
                "InvalidParameterValue",
                "viewparams",
                "VIEWPARAMS does not apply to Transaction.");
        }

        return null;
    }

    private static async Task<WfsRequestParameters> ReadRequestParametersAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        var isPost = HttpMethods.IsPost(context.Request.Method);
        if (!isPost && !WfsTypeNameBinding.HasNamespaceParameters(query))
        {
            return new WfsRequestParameters(query);
        }

        // Only POST and namespace-bound GET requests need a mutable parameter map.
        var values = new Dictionary<string, string>(query.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query)
        {
            values[pair.Key] = pair.Value.FirstOrDefault()?.Trim() ?? string.Empty;
        }

        if (!isPost)
        {
            context.Items[RequestParameterValuesItemKey] = values;
            BindKvpTypeNames(values);
            return new WfsRequestParameters(query, values);
        }

        if (context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            if (form.Sum(static field => field.Key.Length + field.Value.Sum(static value => (long)(value?.Length ?? 0)))
                > MaxXmlRequestBodyBytes)
            {
                throw new RequestBodyTooLargeException();
            }

            foreach (var key in form.Keys)
            {
                var value = form[key].FirstOrDefault();
                values[key] = value?.Trim() ?? string.Empty;
            }

            context.Items[RequestParameterValuesItemKey] = values;
            BindKvpTypeNames(values);
            return new WfsRequestParameters(query, values);
        }

        var document = await WfsXmlRequestBody.ReadAsync(context, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            context.Items[RequestParameterValuesItemKey] = values;
            BindKvpTypeNames(values);
            return new WfsRequestParameters(query, values);
        }

        var root = document.Root ?? throw new InvalidDataException("Invalid WFS XML request body.");
        context.Items[ParsedXmlDocumentItemKey] = document;
        context.Items[RequestParameterValuesItemKey] = values;
        var storedQueryParameters = ApplyXmlParameters(context, root, values);
        StoreParsedXmlParameters(context, values, storedQueryParameters);
        return new WfsRequestParameters(query, values);
    }

    private static Dictionary<string, string>? ApplyXmlParameters(HttpContext context, XElement root, Dictionary<string, string> values)
    {
        SetValue(values, Wfs20Utilities.ParameterNames.Request, root.Name.LocalName);
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.Service, "service");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.Version, "version");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.Sections, "sections");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.AcceptFormats, "acceptFormats");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.AcceptVersions, "acceptVersions");
        CopyNestedElementValues(root, values, Wfs20Utilities.ParameterNames.AcceptVersions, "AcceptVersions", "Version");
        CopyNestedElementValues(root, values, Wfs20Utilities.ParameterNames.Sections, "Sections", "Section");
        CopyNestedElementValues(root, values, Wfs20Utilities.ParameterNames.AcceptFormats, "AcceptFormats", "OutputFormat");
        ApplyLegacyXmlDefaults(root, values);
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.OutputFormat, "outputFormat");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.Count, "count", "maxFeatures");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.StartIndex, "startIndex");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.ResultType, "resultType");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.ValueReference, "valueReference");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.Resolve, "resolve");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.ResolveDepth, "resolveDepth");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.ResolveTimeout, "resolveTimeout");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.LockId, "lockId");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.ReleaseAction, "releaseAction");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.UpdateSequence, "updateSequence");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.TypeNames, "typeNames");
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.TypeName, "typeName");
        var typeNameBudget = new WfsTypeNameBudget();
        BindTypeNames(values, WfsTypeNameBinding.InScopeOf(root), typeNameBudget);
        CopyAttribute(root, values, Wfs20Utilities.ParameterNames.StoredQueryId, "storedQueryId");

        var typeNames = root
            .Elements()
            .Where(element => string.Equals(element.Name.LocalName, "TypeName", StringComparison.OrdinalIgnoreCase))
            .Select(element => WfsTypeNameBinding.BindList(
                element.Value.Trim(), WfsTypeNameBinding.InScopeOf(element), typeNameBudget))
            .Where(value => !string.IsNullOrEmpty(value))
            .ToArray();
        if (typeNames.Length > 0)
        {
            SetValue(values, Wfs20Utilities.ParameterNames.TypeNames, string.Join(",", typeNames));
        }

        var queries = root
            .Elements()
            .Where(element => string.Equals(element.Name.LocalName, "Query", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (queries.Length > 0)
        {
            var parsedQueries = ParseXmlQueries(queries, typeNameBudget);
            context.Items[ParsedXmlQueriesItemKey] = parsedQueries;

            var queryTypeNames = parsedQueries
                .Select(query => query.TypeNames)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (queryTypeNames.Length > 0)
            {
                SetValue(values, Wfs20Utilities.ParameterNames.TypeNames, string.Join(",", queryTypeNames));
            }

            var propertyNames = queries
                .SelectMany(query => query.Elements()
                    .Where(element => string.Equals(element.Name.LocalName, "PropertyName", StringComparison.OrdinalIgnoreCase))
                    .Select(element => element.Value.Trim()))
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (propertyNames.Length > 0)
            {
                SetValue(values, Wfs20Utilities.ParameterNames.PropertyName, string.Join(",", propertyNames));
            }

            ApplySingleOrMultiQueryParameters(values, parsedQueries);
        }

        var storedQuery = root.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "StoredQuery", StringComparison.OrdinalIgnoreCase));
        Dictionary<string, string>? storedQueryParameters = null;
        if (storedQuery != null)
        {
            CopyAttribute(storedQuery, values, Wfs20Utilities.ParameterNames.StoredQueryId, "id");

            foreach (var parameterElement in storedQuery.Elements()
                         .Where(element => string.Equals(element.Name.LocalName, "Parameter", StringComparison.OrdinalIgnoreCase)))
            {
                var parameterName = parameterElement.Attributes()
                    .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "name", StringComparison.OrdinalIgnoreCase))
                    ?.Value;
                if (!string.IsNullOrWhiteSpace(parameterName))
                {
                    storedQueryParameters ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    SetValue(storedQueryParameters, parameterName, parameterElement.Value);
                }
            }
        }

        var storedQueryIds = root
            .Elements()
            .Where(element => string.Equals(element.Name.LocalName, "StoredQueryId", StringComparison.OrdinalIgnoreCase))
            .Select(element => element.Value.Trim())
            .Where(value => value.Length > 0)
            .ToArray();
        if (storedQueryIds.Length > 0)
        {
            SetValue(values, Wfs20Utilities.ParameterNames.StoredQueryId, string.Join(",", storedQueryIds));
        }

        CopyElementValue(root, values, Wfs20Utilities.ParameterNames.ValueReference, "ValueReference");
        return storedQueryParameters;
    }

    private static Wfs20XmlQueryParameters[] ParseXmlQueries(XElement[] queries, WfsTypeNameBudget typeNameBudget)
    {
        var remainingFilterBudget = (int)MaxXmlRequestBodyBytes;
        var parsed = new Wfs20XmlQueryParameters[queries.Length];
        for (var i = 0; i < queries.Length; i++)
        {
            var query = queries[i];
            var filterXml = SerializeQueryFilter(query, remainingFilterBudget);
            if (filterXml is not null)
            {
                remainingFilterBudget -= filterXml.Length;
            }

            parsed[i] = new Wfs20XmlQueryParameters(
                NormalizeXmlTypeNames(query, query.Attributes()
                    .FirstOrDefault(attribute =>
                        string.Equals(attribute.Name.LocalName, "typeNames", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(attribute.Name.LocalName, "typeName", StringComparison.OrdinalIgnoreCase))
                    ?.Value, typeNameBudget),
                string.Join(",", query.Elements()
                    .Where(element => string.Equals(element.Name.LocalName, "PropertyName", StringComparison.OrdinalIgnoreCase))
                    .Select(element => element.Value.Trim())
                    .Where(value => value.Length > 0)),
                query.Attributes()
                    .Where(attribute => string.Equals(attribute.Name.LocalName, "srsName", StringComparison.OrdinalIgnoreCase))
                    .Select(attribute => attribute.Value.Trim())
                    .FirstOrDefault(value => value.Length > 0),
                filterXml,
                ParseXmlSortBy(query));
        }

        return parsed;
    }

    private static string? SerializeQueryFilter(XElement query, int remainingFilterBudget)
    {
        var filterElement = query.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Filter", StringComparison.OrdinalIgnoreCase));
        if (filterElement is null)
        {
            return null;
        }

        if (remainingFilterBudget <= 0)
        {
            throw new InvalidDataException("WFS XML filter content exceeds the maximum allowed size.");
        }

        try
        {
            var serialized = BoundedXmlElementSerializer.SerializeElementWithReferencedNamespaces(
                filterElement,
                remainingFilterBudget);
            return string.IsNullOrWhiteSpace(serialized) ? null : serialized;
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("WFS XML filter content exceeds the maximum allowed size.", ex);
        }
    }

    private static void ApplyLegacyXmlDefaults(XElement root, Dictionary<string, string> values)
    {
        if (!string.Equals(root.Name.NamespaceUri(), "http://www.opengis.net/wfs", StringComparison.Ordinal))
        {
            return;
        }

        if (!values.ContainsKey(Wfs20Utilities.ParameterNames.Service))
        {
            SetValue(values, Wfs20Utilities.ParameterNames.Service, Wfs20Utilities.ServiceType);
        }

        if (!values.ContainsKey(Wfs20Utilities.ParameterNames.Version) &&
            !values.ContainsKey(Wfs20Utilities.ParameterNames.AcceptVersions))
        {
            SetValue(values, Wfs20Utilities.ParameterNames.Version, Wfs11Version);
        }
    }

    private static void CopyNestedElementValues(
        XElement root,
        Dictionary<string, string> values,
        string targetName,
        string containerLocalName,
        string itemLocalName)
    {
        if (values.ContainsKey(targetName))
        {
            return;
        }

        var container = root.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, containerLocalName, StringComparison.OrdinalIgnoreCase));
        if (container is null)
        {
            return;
        }

        var items = container.Elements()
            .Where(element => string.Equals(element.Name.LocalName, itemLocalName, StringComparison.OrdinalIgnoreCase))
            .Select(element => element.Value.Trim())
            .Where(value => value.Length > 0)
            .ToArray();
        if (items.Length > 0)
        {
            SetValue(values, targetName, string.Join(",", items));
        }
    }

    private static string? NormalizeXmlTypeNames(XElement query, string? typeNames, WfsTypeNameBudget budget)
    {
        if (string.IsNullOrWhiteSpace(typeNames))
        {
            return null;
        }

        var bound = WfsTypeNameBinding.BindList(typeNames, WfsTypeNameBinding.InScopeOf(query), budget);
        if (string.IsNullOrWhiteSpace(bound))
        {
            return null;
        }

        return string.Join(
            ",",
            bound.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static void BindKvpTypeNames(Dictionary<string, string> values)
    {
        if (WfsTypeNameBinding.FromParameters(values) is { } namespaceOfPrefix)
        {
            BindTypeNames(values, namespaceOfPrefix, new WfsTypeNameBudget());
        }
    }

    private static void BindTypeNames(
        Dictionary<string, string> values,
        Func<string, string?> namespaceOfPrefix,
        WfsTypeNameBudget budget)
    {
        foreach (var name in new[] { Wfs20Utilities.ParameterNames.TypeNames, Wfs20Utilities.ParameterNames.TypeName })
        {
            if (values.TryGetValue(name, out var typeNames) && !string.IsNullOrWhiteSpace(typeNames))
            {
                values[name] = WfsTypeNameBinding.BindList(typeNames, namespaceOfPrefix, budget)!;
            }
        }
    }

    private static string? ParseXmlSortBy(XElement query)
    {
        var sortBy = query.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "SortBy", StringComparison.OrdinalIgnoreCase));
        if (sortBy == null)
        {
            return null;
        }

        var clauses = sortBy.Elements()
            .Where(element => string.Equals(element.Name.LocalName, "SortProperty", StringComparison.OrdinalIgnoreCase))
            .Select(ParseXmlSortProperty)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();

        return clauses.Length == 0 ? null : string.Join(",", clauses);
    }

    private static string? ParseXmlSortProperty(XElement sortProperty)
    {
        var valueReference = sortProperty.Elements()
            .FirstOrDefault(element =>
                string.Equals(element.Name.LocalName, "ValueReference", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(element.Name.LocalName, "PropertyName", StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim();
        if (string.IsNullOrWhiteSpace(valueReference))
        {
            return null;
        }

        var sortOrder = sortProperty.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "SortOrder", StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim();
        if (string.Equals(sortOrder, "DESC", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sortOrder, "D", StringComparison.OrdinalIgnoreCase))
        {
            return $"{valueReference} D";
        }

        return $"{valueReference} A";
    }

    private static void ApplySingleOrMultiQueryParameters(
        Dictionary<string, string> values,
        Wfs20XmlQueryParameters[] parsedQueries)
    {
        if (parsedQueries.Length == 1)
        {
            var singleQuery = parsedQueries[0];
            SetIfNonWhiteSpace(values, Wfs20Utilities.ParameterNames.SrsName, singleQuery.SrsName);
            SetIfNonWhiteSpace(values, Wfs20Utilities.ParameterNames.Filter, singleQuery.Filter);
            SetIfNonWhiteSpace(values, Wfs20Utilities.ParameterNames.SortBy, singleQuery.SortBy);
            return;
        }

        SetIfNonWhiteSpace(
            values,
            Wfs20Utilities.ParameterNames.Filter,
            parsedQueries.Select(query => query.Filter).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)));

        if (values.TryGetValue(Wfs20Utilities.ParameterNames.Version, out var version) && IsLegacyWfsVersion(version))
        {
            SetIfNonWhiteSpace(
                values,
                Wfs20Utilities.ParameterNames.SrsName,
                parsedQueries.Select(query => query.SrsName).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)));
            SetIfNonWhiteSpace(
                values,
                Wfs20Utilities.ParameterNames.SortBy,
                parsedQueries.Select(query => query.SortBy).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)));
        }
    }

    private static void SetIfNonWhiteSpace(Dictionary<string, string> values, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            SetValue(values, key, value);
        }
    }

    private static bool TryGetParsedXmlQueries(HttpContext context, out Wfs20XmlQueryParameters[] queries)
    {
        if (context.Items.TryGetValue(ParsedXmlQueriesItemKey, out var value) &&
            value is Wfs20XmlQueryParameters[] parsedQueries &&
            parsedQueries.Length > 0)
        {
            queries = parsedQueries;
            return true;
        }

        queries = [];
        return false;
    }

    private static void CopyAttribute(
        XElement element,
        Dictionary<string, string> values,
        string targetName,
        params string[] attributeNames)
    {
        var value = attributeNames
            .Select(attributeName => element.Attributes()
                .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, attributeName, StringComparison.OrdinalIgnoreCase))
                ?.Value)
            .FirstOrDefault(candidate => candidate is not null);

        if (value is not null)
        {
            SetRawValue(values, targetName, value);
        }
    }

    private static void CopyElementValue(
        XElement root,
        Dictionary<string, string> values,
        string targetName,
        string elementName)
    {
        var value = root.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, elementName, StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (value is not null)
        {
            SetRawValue(values, targetName, value);
        }
    }

    private static void SetValue(Dictionary<string, string> values, string key, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            values[key] = value.Trim();
        }
    }

    private static void SetRawValue(Dictionary<string, string> values, string key, string value)
        => values[key] = value.Trim();

    // Same bytes and headers as Results.Content(xml, "application/xml", Encoding.UTF8) over the document an
    // XmlWriter wrote into a UTF-8 StringWriter (declaration encoding="utf-8", no BOM), written into a pooled
    // UTF-8 buffer instead of a growing StringBuilder, its string copy and a second encoding.
    internal static PooledUtf8ContentResult BuildCapabilitiesResult(WfsCapabilities capabilities)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            OmitXmlDeclaration = false
        };

        var buffer = new PooledByteBuffer();
        try
        {
            using (var writer = OutputXmlWriter.Open(buffer, settings))
            {
                WriteCapabilitiesDocument(writer, capabilities);
            }

            return new PooledUtf8ContentResult(buffer, CapabilitiesUtf8ContentType);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    internal static void WriteCapabilitiesDocument(XmlWriter writer, WfsCapabilities capabilities)
    {
        writer.WriteStartDocument();
        // WFS-namespace elements are written with an explicit empty prefix so the
        // document keeps the default-namespace shape (<FeatureTypeList>, not
        // <wfs:FeatureTypeList>) even though a "wfs" prefix is also bound below.
        writer.WriteStartElement(string.Empty, "WFS_Capabilities", Wfs20Utilities.WfsNamespace);

        // Bind "wfs" explicitly, and bind it BEFORE any other declaration whose URI
        // contains "wfs" (notably xmlns:honua="http://honua.io/wfs"). Real WFS clients
        // resolve the service namespace by prefix and fall back to a substring match on
        // the declared URIs: ows4R (the R OGC client) does exactly that, so with only a
        // default-namespace binding it resolved "wfs" to http://honua.io/wfs and parsed
        // ZERO feature types out of an otherwise valid capabilities document. Declaring
        // the conventional prefix (as GeoServer/MapServer do) is a pure addition: element
        // names, schema validity and every namespace-correct client are unaffected.
        writer.WriteAttributeString("xmlns", "wfs", null, Wfs20Utilities.WfsNamespace);
        foreach (var binding in capabilities.Namespaces.ToArray()
            .Where(binding => !string.IsNullOrEmpty(binding.Name) && binding.Name != "wfs"))
        {
            writer.WriteAttributeString("xmlns", binding.Name, null, binding.Namespace);
        }

        writer.WriteAttributeString("version", capabilities.Version);
        if (!string.IsNullOrEmpty(capabilities.UpdateSequence))
        {
            writer.WriteAttributeString("updateSequence", capabilities.UpdateSequence);
        }

        writer.WriteAttributeString("xsi", "schemaLocation", Wfs20Utilities.XsiNamespace, capabilities.SchemaLocation);

        WriteServiceIdentification(writer, capabilities.ServiceIdentification);
        WriteServiceProvider(writer, capabilities.ServiceProvider);
        WriteOperationsMetadata(writer, capabilities.OperationsMetadata);
        WriteFeatureTypeList(writer, capabilities.FeatureTypeList);
        WriteFilterCapabilities(writer, capabilities.FilterCapabilities);

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    // OWS ContactInfo children in schema order: Phone, Address, OnlineResource.
    private static void WriteOwsContactInfo(XmlWriter writer, ContactInfo info)
    {
        writer.WriteStartElement("ContactInfo", Wfs20Utilities.OwsNamespace);
        if (info.Phone is { Voice: { } voice })
        {
            writer.WriteStartElement("Phone", Wfs20Utilities.OwsNamespace);
            WriteOwsElement(writer, "Voice", voice);
            writer.WriteEndElement();
        }

        if (info.Address is { } address)
        {
            writer.WriteStartElement("Address", Wfs20Utilities.OwsNamespace);
            WriteOwsElement(writer, "ElectronicMailAddress", address.ElectronicMailAddress);
            writer.WriteEndElement();
        }

        if (info.OnlineResource is { } online)
        {
            writer.WriteStartElement("OnlineResource", Wfs20Utilities.OwsNamespace);
            writer.WriteAttributeString("href", Wfs20Utilities.XLinkNamespace, online.Href);
            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    private static void WriteOwsElement(XmlWriter writer, string localName, string? value)
    {
        if (value is null)
        {
            return;
        }

        writer.WriteElementString(localName, Wfs20Utilities.OwsNamespace, value);
    }

    private static void WriteServiceIdentification(XmlWriter writer, ServiceIdentification? identification)
    {
        if (identification is null)
        {
            return;
        }

        writer.WriteStartElement("ServiceIdentification", Wfs20Utilities.OwsNamespace);
        WriteOwsElement(writer, "Title", identification.Title);
        WriteOwsElement(writer, "Abstract", identification.Abstract);
        if (identification.Keywords is { Length: > 0 })
        {
            writer.WriteStartElement("Keywords", Wfs20Utilities.OwsNamespace);
            foreach (var keyword in identification.Keywords)
            {
                WriteOwsElement(writer, "Keyword", keyword);
            }

            writer.WriteEndElement();
        }

        WriteOwsElement(writer, "ServiceType", identification.ServiceType);
        foreach (var version in identification.ServiceTypeVersion)
        {
            WriteOwsElement(writer, "ServiceTypeVersion", version);
        }

        WriteOwsElement(writer, "Fees", identification.Fees);
        WriteOwsElement(writer, "AccessConstraints", identification.AccessConstraints);
        writer.WriteEndElement();
    }

    private static void WriteServiceProvider(XmlWriter writer, Models.ServiceProvider? provider)
    {
        if (provider is null)
        {
            return;
        }

        writer.WriteStartElement("ServiceProvider", Wfs20Utilities.OwsNamespace);
        WriteOwsElement(writer, "ProviderName", provider.ProviderName);
        if (provider.ProviderSite is not null)
        {
            writer.WriteStartElement("ProviderSite", Wfs20Utilities.OwsNamespace);
            writer.WriteAttributeString("href", Wfs20Utilities.XLinkNamespace, provider.ProviderSite.Href);
            writer.WriteEndElement();
        }

        if (provider.ServiceContact is { } contact)
        {
            writer.WriteStartElement("ServiceContact", Wfs20Utilities.OwsNamespace);
            WriteOwsElement(writer, "IndividualName", contact.IndividualName);
            WriteOwsElement(writer, "PositionName", contact.PositionName);
            if (contact.ContactInfo is { } info)
            {
                WriteOwsContactInfo(writer, info);
            }

            WriteOwsElement(writer, "Role", contact.Role);
            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    private static void WriteOperationsMetadata(XmlWriter writer, OperationsMetadata? metadata)
    {
        if (metadata is null)
        {
            return;
        }

        writer.WriteStartElement("OperationsMetadata", Wfs20Utilities.OwsNamespace);
        foreach (var operation in metadata.Operations)
        {
            writer.WriteStartElement("Operation", Wfs20Utilities.OwsNamespace);
            writer.WriteAttributeString("name", operation.Name);
            foreach (var dcp in operation.DCP)
            {
                writer.WriteStartElement("DCP", Wfs20Utilities.OwsNamespace);
                writer.WriteStartElement("HTTP", Wfs20Utilities.OwsNamespace);
                WriteHttpMethods(writer, "Get", dcp.Http.Get);
                WriteHttpMethods(writer, "Post", dcp.Http.Post);
                writer.WriteEndElement();
                writer.WriteEndElement();
            }

            WriteParameters(writer, operation.Parameters);
            WriteConstraints(writer, operation.Constraints);
            writer.WriteEndElement();
        }

        WriteParameters(writer, metadata.Parameters);
        WriteConstraints(writer, metadata.Constraints);
        writer.WriteEndElement();
    }

    private static void WriteHttpMethods(XmlWriter writer, string localName, Models.HttpMethod[]? methods)
    {
        if (methods is null)
        {
            return;
        }

        foreach (var method in methods)
        {
            writer.WriteStartElement(localName, Wfs20Utilities.OwsNamespace);
            writer.WriteAttributeString("href", Wfs20Utilities.XLinkNamespace, method.Href);
            writer.WriteEndElement();
        }
    }

    private static void WriteParameters(XmlWriter writer, Parameter[]? parameters)
    {
        if (parameters is null)
        {
            return;
        }

        foreach (var parameter in parameters)
        {
            writer.WriteStartElement("Parameter", Wfs20Utilities.OwsNamespace);
            writer.WriteAttributeString("name", parameter.Name);
            WriteAllowedValues(writer, parameter.AllowedValues);
            if (parameter.AnyValue is not null)
            {
                writer.WriteStartElement("AnyValue", Wfs20Utilities.OwsNamespace);
                writer.WriteEndElement();
            }

            if (parameter.NoValues is not null)
            {
                writer.WriteStartElement("NoValues", Wfs20Utilities.OwsNamespace);
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }
    }

    private static void WriteConstraints(XmlWriter writer, Constraint[]? constraints)
    {
        if (constraints is null)
        {
            return;
        }

        foreach (var constraint in constraints)
        {
            writer.WriteStartElement("Constraint", Wfs20Utilities.OwsNamespace);
            writer.WriteAttributeString("name", constraint.Name);
            WriteAllowedValues(writer, constraint.AllowedValues);
            if (constraint.AnyValue is not null)
            {
                writer.WriteStartElement("AnyValue", Wfs20Utilities.OwsNamespace);
                writer.WriteEndElement();
            }

            if (constraint.NoValues is not null)
            {
                writer.WriteStartElement("NoValues", Wfs20Utilities.OwsNamespace);
                writer.WriteEndElement();
            }

            WriteOwsElement(writer, "DefaultValue", constraint.DefaultValue);
            writer.WriteEndElement();
        }
    }

    private static void WriteAllowedValues(XmlWriter writer, AllowedValues? allowedValues)
    {
        if (allowedValues is null)
        {
            return;
        }

        writer.WriteStartElement("AllowedValues", Wfs20Utilities.OwsNamespace);
        foreach (var value in allowedValues.Values)
        {
            WriteOwsElement(writer, "Value", value);
        }

        writer.WriteEndElement();
    }

    private static void WriteFeatureTypeList(XmlWriter writer, FeatureTypeList? featureTypeList)
    {
        if (featureTypeList is null)
        {
            return;
        }

        writer.WriteStartElement(string.Empty, "FeatureTypeList", Wfs20Utilities.WfsNamespace);
        foreach (var featureType in featureTypeList.FeatureTypes)
        {
            writer.WriteStartElement(string.Empty, "FeatureType", Wfs20Utilities.WfsNamespace);
            writer.WriteElementString(string.Empty, "Name", Wfs20Utilities.WfsNamespace, featureType.Name);
            writer.WriteElementString(string.Empty, "Title", Wfs20Utilities.WfsNamespace, featureType.Title);
            if (featureType.Abstract is not null)
            {
                writer.WriteElementString(string.Empty, "Abstract", Wfs20Utilities.WfsNamespace, featureType.Abstract);
            }

            if (featureType.Keywords is { Length: > 0 })
            {
                writer.WriteStartElement("Keywords", Wfs20Utilities.OwsNamespace);
                foreach (var keyword in featureType.Keywords)
                {
                    WriteOwsElement(writer, "Keyword", keyword);
                }

                writer.WriteEndElement();
            }

            writer.WriteElementString(string.Empty, "DefaultCRS", Wfs20Utilities.WfsNamespace, featureType.DefaultCRS);
            if (featureType.OtherCRS is not null)
            {
                foreach (var otherCrs in featureType.OtherCRS)
                {
                    writer.WriteElementString(string.Empty, "OtherCRS", Wfs20Utilities.WfsNamespace, otherCrs);
                }
            }

            if (featureType.OutputFormats is { } outputFormats)
            {
                writer.WriteStartElement(string.Empty, "OutputFormats", Wfs20Utilities.WfsNamespace);
                foreach (var format in outputFormats.Formats)
                {
                    writer.WriteElementString(string.Empty, "Format", Wfs20Utilities.WfsNamespace, format);
                }

                writer.WriteEndElement();
            }

            if (featureType.WGS84BoundingBox is { } bbox)
            {
                writer.WriteStartElement("WGS84BoundingBox", Wfs20Utilities.OwsNamespace);
                writer.WriteAttributeString("crs", bbox.Crs);
                WriteOwsElement(writer, "LowerCorner", bbox.LowerCorner);
                WriteOwsElement(writer, "UpperCorner", bbox.UpperCorner);
                writer.WriteEndElement();
            }

            if (featureType.MetadataURLs is not null)
            {
                foreach (var metadataUrl in featureType.MetadataURLs)
                {
                    writer.WriteStartElement(string.Empty, "MetadataURL", Wfs20Utilities.WfsNamespace);
                    if (metadataUrl.Type is not null)
                    {
                        writer.WriteAttributeString("type", metadataUrl.Type);
                    }

                    if (metadataUrl.Format is not null)
                    {
                        writer.WriteAttributeString("format", metadataUrl.Format);
                    }

                    writer.WriteString(metadataUrl.Href);
                    writer.WriteEndElement();
                }
            }

            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    private static void WriteFilterCapabilities(XmlWriter writer, FilterCapabilities? filterCapabilities)
    {
        if (filterCapabilities is null)
        {
            return;
        }

        writer.WriteStartElement("Filter_Capabilities", Wfs20Utilities.FesNamespace);

        writer.WriteStartElement("Conformance", Wfs20Utilities.FesNamespace);
        foreach (var constraint in filterCapabilities.Conformance.Constraints)
        {
            writer.WriteStartElement("Constraint", Wfs20Utilities.FesNamespace);
            writer.WriteAttributeString("name", constraint.Name);
            WriteAllowedValues(writer, constraint.AllowedValues);
            if (constraint.AnyValue is not null)
            {
                writer.WriteStartElement("AnyValue", Wfs20Utilities.OwsNamespace);
                writer.WriteEndElement();
            }

            if (constraint.NoValues is not null)
            {
                writer.WriteStartElement("NoValues", Wfs20Utilities.OwsNamespace);
                writer.WriteEndElement();
            }

            WriteOwsElement(writer, "DefaultValue", constraint.DefaultValue);
            writer.WriteEndElement();
        }

        writer.WriteEndElement();

        if (filterCapabilities.IdCapabilities is { ResourceIdentifiers: { } resourceIdentifiers })
        {
            writer.WriteStartElement("Id_Capabilities", Wfs20Utilities.FesNamespace);
            foreach (var identifier in resourceIdentifiers)
            {
                writer.WriteStartElement("ResourceIdentifier", Wfs20Utilities.FesNamespace);
                writer.WriteAttributeString("name", identifier.Name);
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        if (filterCapabilities.ScalarCapabilities is { } scalar)
        {
            writer.WriteStartElement("Scalar_Capabilities", Wfs20Utilities.FesNamespace);
            if (scalar.LogicalOperators is not null)
            {
                writer.WriteStartElement("LogicalOperators", Wfs20Utilities.FesNamespace);
                writer.WriteEndElement();
            }

            if (scalar.ComparisonOperators is { Operators: { } comparisonOperators })
            {
                writer.WriteStartElement("ComparisonOperators", Wfs20Utilities.FesNamespace);
                foreach (var op in comparisonOperators)
                {
                    writer.WriteStartElement("ComparisonOperator", Wfs20Utilities.FesNamespace);
                    writer.WriteAttributeString("name", op.Name);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        if (filterCapabilities.SpatialCapabilities is { } spatial)
        {
            writer.WriteStartElement("Spatial_Capabilities", Wfs20Utilities.FesNamespace);
            if (spatial.GeometryOperands is { Operands: { } geometryOperands })
            {
                writer.WriteStartElement("GeometryOperands", Wfs20Utilities.FesNamespace);
                foreach (var operand in geometryOperands)
                {
                    writer.WriteStartElement("GeometryOperand", Wfs20Utilities.FesNamespace);
                    writer.WriteAttributeString("name", FormatQualifiedName(writer, operand.Name));
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            if (spatial.SpatialOperators is { Operators: { } spatialOperators })
            {
                writer.WriteStartElement("SpatialOperators", Wfs20Utilities.FesNamespace);
                foreach (var op in spatialOperators)
                {
                    writer.WriteStartElement("SpatialOperator", Wfs20Utilities.FesNamespace);
                    writer.WriteAttributeString("name", op.Name);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        if (filterCapabilities.TemporalCapabilities is { } temporal)
        {
            writer.WriteStartElement("Temporal_Capabilities", Wfs20Utilities.FesNamespace);
            if (temporal.TemporalOperands is { Operands: { } temporalOperands })
            {
                writer.WriteStartElement("TemporalOperands", Wfs20Utilities.FesNamespace);
                foreach (var operand in temporalOperands)
                {
                    writer.WriteStartElement("TemporalOperand", Wfs20Utilities.FesNamespace);
                    writer.WriteAttributeString("name", FormatQualifiedName(writer, operand.Name));
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            if (temporal.TemporalOperators is { Operators: { } temporalOperators })
            {
                writer.WriteStartElement("TemporalOperators", Wfs20Utilities.FesNamespace);
                foreach (var op in temporalOperators)
                {
                    writer.WriteStartElement("TemporalOperator", Wfs20Utilities.FesNamespace);
                    writer.WriteAttributeString("name", op.Name);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    private static string FormatQualifiedName(XmlWriter writer, XmlQualifiedName name)
    {
        var prefix = writer.LookupPrefix(name.Namespace);
        return string.IsNullOrEmpty(prefix) ? name.Name : $"{prefix}:{name.Name}";
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Infrastructure.Validation;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;
using BoundingBoxOrdinates = Honua.Core.Features.Validation.BoundingBoxOrdinates;

using Honua.Core.Features.Metadata.Services;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    private const string LoggerCategory = "Honua.Protocols.Ogc.Classic.Wms.WmsRequestHandlers";
    private const int WmsMaxImageDimension = 4096;
    private const string Wms13Version = "1.3.0";
    private const string Wms111Version = "1.1.1";
    private const string WmsCapabilitiesMimeType = "text/xml";
    private const string Wms111CapabilitiesMimeType = "application/vnd.ogc.wms_xml";
    private const string WmsXmlExceptionMimeType = "text/xml";
    private const string WmsSeXmlExceptionMimeType = "application/vnd.ogc.se_xml";
    private const string WmsGmlFeatureInfoSchemaRequest = "GetFeatureInfoSchema";
    private const string WmsCapabilitiesSchemaLocation = "http://www.opengis.net/wms http://schemas.opengis.net/wms/1.3.0/capabilities_1_3_0.xsd";
    private const string Wms111CapabilitiesDtd = "http://schemas.opengis.net/wms/1.1.1/WMS_MS_Capabilities.dtd";
    private const double WmsWebMercatorMax = SpatialConstants.WebMercatorExtent;
    private const long MinUnixTimeMilliseconds = -62_135_596_800_000L;
    private const long MaxUnixTimeMilliseconds = 253_402_300_799_999L;
    private const string WmsWarningHeaderName = "Warning";
    private const string WmsProtocolName = "Wms";
    private static readonly Version _wms13SemanticVersion = new(1, 3, 0);
    private static readonly string[] _wms13CapabilitiesMediaTypes = [WmsCapabilitiesMimeType];
    private static readonly string[] _wms111CapabilitiesMediaTypes = [Wms111CapabilitiesMimeType, WmsCapabilitiesMimeType];
    private static readonly string WmsCapabilitiesUtf8ContentType = PooledUtf8ContentResult.WithUtf8Charset(WmsCapabilitiesMimeType);
    private static readonly string Wms111CapabilitiesUtf8ContentType = PooledUtf8ContentResult.WithUtf8Charset(Wms111CapabilitiesMimeType);

    private readonly record struct WmsLayer(
        MetadataV2Object Resource,
        MetadataV2Layer Publication,
        int StorageLayerId,
        string Identifier,
        MetadataV2GraphSnapshot Snapshot)
    {
        public PrefetchedStyle? PrefetchedStyle { get; init; }

        public OgcClassicFilterFields FilterFields => new(Resource, Publication.FieldAliases);

        public async Task<Feature?> ReadFirstFeatureAsync(IFeatureReader reader, FeatureQuery query, CancellationToken cancellationToken)
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(Publication);
            if (reader is IStreamingFeatureStore streaming)
            {
                await foreach (var feature in streaming.StreamFeaturesAsync(StorageLayerId, query, cancellationToken)
                    .WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    return feature;
                }

                return null;
            }

            var result = await reader.QueryAsync(StorageLayerId, query, cancellationToken).ConfigureAwait(false);
            return result.Items.IsDefaultOrEmpty ? null : result.Items[0];
        }
    }

    internal static async Task<IResult> HandleWms(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        if (!RouteValidationHelpers.TryValidateServiceId(context, out var serviceId))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "Service ID is required.");
        }

        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger(LoggerCategory);

        try
        {
            var query = context.Request.Query;
            var service = GetQueryValue(query, "SERVICE");
            var requestType = NormalizeWmsRequestType(GetQueryValue(query, "REQUEST"));
            var version = GetRequestedWmsVersion(query);

            if (!string.Equals(service, "WMS", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(service))
            {
                return CreateWmsServiceException(context, "InvalidParameterValue", "SERVICE must be WMS.");
            }

            var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
            var serviceResult = await resourceValidator.ValidateServiceV2Async(serviceId, cancellationToken);
            serviceResult = ServiceResourceValidationHelpers.ValidateResolvedServicePath(context, serviceResult);
            if (!serviceResult.IsValid)
            {
                var errorMessage = serviceResult.ErrorMessage ?? "Service not found.";
                if (serviceResult.ErrorCode == ResourceValidationError.InvalidIdentifier)
                {
                    return CreateWmsServiceException(context, "InvalidParameterValue", errorMessage);
                }

                return CreateWmsServiceException(context, "LayerNotDefined", errorMessage, StatusCodes.Status404NotFound);
            }

            var svcDef = serviceResult.Resource!;
            if (!ServiceProtocols.IsProtocolEnabled(svcDef, WmsProtocolName))
            {
                return CreateWmsServiceException(context, "OperationNotSupported", "WMS protocol is not enabled for this service.");
            }

            var snapshot = serviceResult.Snapshot ?? await context.RequestServices
                .GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync(cancellationToken).ConfigureAwait(false);

            var wmsLayers = ResolveWmsLayers(snapshot, svcDef, context);
            var mapParameters = string.Equals(requestType, "GetMap", StringComparison.OrdinalIgnoreCase)
                ? ReadWmsMapParameters(query) : default;
            var validatedMapLayer = serviceResult.Snapshot is not null && HttpMethods.IsGet(context.Request.Method)
                && mapParameters.Parameters?.Layers is { } requestedLayer && !requestedLayer.Contains(',')
                ? requestedLayer.Trim() : null;

            var (accessibleLayers, challengeLayers, accessError) = await ResolveAuthorizedWmsLayersAsync(
                context, (svcDef, wmsLayers, validatedMapLayer), cancellationToken).ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            if (wmsLayers.Length == 0 && !string.IsNullOrWhiteSpace(requestType) &&
                !string.Equals(requestType, "GetCapabilities", StringComparison.OrdinalIgnoreCase))
            {
                return CreateWmsServiceException(context, "LayerNotDefined", "No accessible WMS layers are available for this service.");
            }

            if (string.IsNullOrWhiteSpace(requestType) ||
                string.Equals(requestType, "GetCapabilities", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryNegotiateWmsCapabilitiesVersion(version, out var capabilitiesVersion))
                {
                    return CreateWmsServiceException(
                        context,
                        "InvalidParameterValue",
                        $"Invalid WMS VERSION '{version}'.");
                }

                if (!XmlContentNegotiation.IsXmlAccepted(
                        context.Request.Headers.Accept.ToString(),
                        GetWmsCapabilitiesMediaTypes(capabilitiesVersion)))
                {
                    return Results.StatusCode(StatusCodes.Status406NotAcceptable);
                }

                OgcClassicLog.WmsRequested(logger, serviceId, "GetCapabilities");
                var advertisedAccessible = accessibleLayers.Where(static l => l.Publication.IsAdvertised()).ToArray();
                var advertisedChallenge = challengeLayers.Where(static l => l.Publication.IsAdvertised()).ToArray();
                var cacheKey = CapabilitiesDocumentCacheHelper.BuildWmsKey(
                    new WmsCapabilitiesCacheRequest { Context = context, SnapshotEtag = snapshot.Etag, ServiceId = svcDef.Metadata.Id, Version = capabilitiesVersion },
                    Array.ConvertAll(advertisedAccessible, static l => new CachedLayerIdentity(l.StorageLayerId, l.Resource, l.Publication)),
                    Array.ConvertAll(advertisedChallenge, static l => new CachedLayerIdentity(l.StorageLayerId, l.Resource, l.Publication)));
                return await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(context, cacheKey, async () =>
                {
                    var metadataService = svcDef with { Metadata = PublishedMetadataProjection.ForCapabilities(snapshot.Graph, svcDef) };
                    var capabilities = PooledTextBuilder.Rent();
                    try
                    {
                        await BuildWmsCapabilities(capabilities, context, metadataService, new(advertisedAccessible, advertisedChallenge), capabilitiesVersion).ConfigureAwait(false);
                        return PooledTextBuilder.ToUtf8Result(capabilities, GetWmsCapabilitiesUtf8ContentType(capabilitiesVersion));
                    }
                    finally
                    {
                        PooledTextBuilder.Return(capabilities);
                    }
                }).ConfigureAwait(false);
            }

            if (string.Equals(requestType, "GetMap", StringComparison.OrdinalIgnoreCase))
            {
                var mapRequest = new WmsMapRequest
                {
                    ServiceId = serviceId,
                    Service = svcDef,
                    AccessibleLayers = accessibleLayers,
                    Parameters = mapParameters
                };
                return await HandleWmsGetMap(context, mapRequest, logger);
            }

            if (string.Equals(requestType, "GetFeatureInfo", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleWmsGetFeatureInfo(context, svcDef, accessibleLayers, serviceId, logger);
            }

            if (string.Equals(requestType, WmsGmlFeatureInfoSchemaRequest, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Content(
                    BuildWmsGmlFeatureInfoSchema(),
                    "application/xml",
                    Encoding.UTF8,
                    StatusCodes.Status200OK);
            }

            if (string.Equals(requestType, "GetLegendGraphic", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleWmsGetLegendGraphic(context, accessibleLayers, serviceId, logger);
            }

            return CreateWmsServiceException(context, "OperationNotSupported", $"Unsupported WMS REQUEST '{requestType}'.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NotSupportedException ex)
        {
            // Read-only providers (MySQL/MariaDB, SQL Server) throw
            // NotSupportedException for operations such as applying a
            // TemporalFilter. Surface as a protocol-level error (HTTP 400)
            // with code OperationNotSupported instead of NoApplicableCode 500
            // so WMS clients can distinguish "request not supported on this
            // layer" from "server failed".
            OgcClassicLog.WmsFailed(logger, serviceId, ex.Message, ex);
            return CreateWmsServiceException(
                context,
                "OperationNotSupported",
                "WMS request includes an option the configured feature provider does not support.",
                StatusCodes.Status400BadRequest);
        }
        catch (ResourceAccessDeniedException ex)
        {
            OgcClassicLog.WmsFailed(logger, serviceId, ex.Message, ex);
            return CreateWmsFailure(context, ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: outermost WMS request-dispatch boundary. Already
            // logged (with exception) and mapped to a WMS ServiceExceptionReport.
            OgcClassicLog.WmsFailed(logger, serviceId, ex.Message, ex);
            return CreateWmsFailure(context, ex);
        }
    }

    // A layer/read refusal keeps its 403 XML report, a FILTER naming a field the caller's read policy withholds
    // is a request error, a layer source refusal keeps its mapped status and message, and any other failure at
    // the dispatch boundary is a server fault.
    private static IResult CreateWmsFailure(HttpContext context, Exception exception)
    {
        if (exception is ResourceAccessDeniedException)
        {
            return CreateWmsAccessDeniedReport(
                context, AccessPolicyHelpers.AccessForbiddenMessage, StatusCodes.Status403Forbidden);
        }

        if (exception is MaskedFieldReferenceException)
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "WMS request includes an invalid FILTER.", StatusCodes.Status400BadRequest);
        }

        if (ExceptionMapper.IsRetryableServiceUnavailable(exception))
        {
            if (ExceptionMapper.GetRetryAfterSeconds(exception) is > 0 and var retryAfterSeconds)
            {
                context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            }

            return CreateWmsServiceException(
                context,
                "NoApplicableCode",
                "The service is temporarily unavailable. Please try again later.",
                StatusCodes.Status503ServiceUnavailable);
        }

        if (ExceptionMapper.IsLayerSourceRefusal(exception))
        {
            var mapped = ExceptionMapper.Map(exception);
            return CreateWmsServiceException(context, "NoApplicableCode", mapped.Detail, mapped.StatusCode);
        }

        return CreateWmsServiceException(context, "NoApplicableCode", "WMS request failed.", StatusCodes.Status500InternalServerError);
    }

    private static WmsLayer[] ResolveWmsLayers(MetadataV2GraphSnapshot snapshot, MetadataV2Service service, HttpContext context)
    {
        var layers = new List<WmsLayer>();
        var layerNames = OgcLayerName.ForService(snapshot, service);
        foreach (var publication in snapshot.Index.PublicationsByService[service.Metadata.Id])
        {
            var resource = snapshot.ResolveResource(publication);
            if (!ServiceProtocols.IsProtocolEnabled(service, publication, WmsProtocolName)
                || !snapshot.IsRoutable(publication) || !OgcClassicRasterSupport.IsRenderableResource(resource!)
                || !TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
            {
                continue;
            }
            var routableResource = resource!;

            var storageLayerId = snapshot.ResolveStorageLayerId(publication, routableResource);
            if (!storageLayerId.HasValue)
            {
                continue;
            }

            var identifier = layerNames[publication.Metadata.Id].Qualified;
            layers.Add(new WmsLayer(routableResource, publication, storageLayerId.Value, identifier, snapshot));
        }

        return layers.GroupBy(static layer => layer.Identifier, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(static layer => layer.Publication.IsPrimary)
                .ThenBy(static layer => layer.Publication.Metadata.Id, StringComparer.Ordinal).First())
            .OrderBy(static layer => layer.Identifier, StringComparer.Ordinal).ToArray();
    }

    private static async Task<IFeatureReader> ResolveLayerReaderAsync(
        HttpContext context,
        WmsLayer layer,
        IFeatureReader fallback,
        CancellationToken cancellationToken)
    {
        var router = context.RequestServices.GetService<FeatureProviderQueryRouter>();
        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (router is null || graphProvider is null)
        {
            return fallback;
        }

        if (!layer.Snapshot.Index.ServicesById.TryGetValue(layer.Publication.ServiceId, out var service))
        {
            return fallback;
        }

        var read = await StorageBoundFeatureReader.ResolveAsync(
                fallback,
                router,
                layer.Snapshot,
                service,
                layer.Resource,
                layer.Publication,
                layer.StorageLayerId,
                FeatureProviderReadOperation.Query,
                cancellationToken)
            .ConfigureAwait(false);
        return read.UseInjectedReader ? fallback : read.Reader;
    }

    private static string GetWmsLayerDisplayName(WmsLayer layer)
        => layer.Identifier;

    // A layer that declares its own time dimension in metadata owns that dimension:
    // the server neither advertises a data-derived one nor filters the layer by TIME.
    private static bool HasDeclaredTimeDimension(WmsLayer layer)
        => OgcClassicDeclaredDimensions.HasWmsTimeDimension(layer.Resource);

    private static int GetWmsMaxLayersPerRequest(HttpContext context)
        => MapLayerRequestLimit.Resolve(context.RequestServices);

    private static IResult? ValidateWmsLayerTokenCount(
        HttpContext context,
        string parameterName,
        int tokenCount,
        int maxLayers)
    {
        if (tokenCount <= maxLayers)
        {
            return null;
        }

        return CreateWmsServiceException(
            context,
            "InvalidParameterValue",
            $"{parameterName} must name at most {maxLayers.ToString(CultureInfo.InvariantCulture)} layers.");
    }

    private static (WmsLayer[] Layers, SqlFragment?[]? Filters) DeduplicateWmsLayers(
        WmsLayer[] layers,
        SqlFragment?[]? filters)
    {
        if (layers.Length <= 1)
        {
            return (layers, filters);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<int>(layers.Length);
        for (var i = 0; i < layers.Length; i++)
        {
            if (seen.Add(layers[i].Publication.Metadata.Id))
            {
                kept.Add(i);
            }
        }

        if (kept.Count == layers.Length)
        {
            return (layers, filters);
        }

        WmsLayer[] keptLayers = [.. kept.Select(index => layers[index])];
        if (filters is null)
        {
            return (keptLayers, null);
        }

        SqlFragment?[] keptFilters = [.. kept.Select(index => filters[index])];
        return (keptLayers, keptFilters);
    }

    private static WmsLayer[] ResolveSingleWmsLayer(WmsLayer[] accessibleLayers, string identifier)
    {
        foreach (var layer in accessibleLayers)
        {
            if (string.Equals(layer.Identifier, identifier, StringComparison.Ordinal))
            {
                return [layer];
            }
        }

        return [];
    }

    private static bool TryResolveWmsRequestedLayers(
        WmsLayer[] accessibleLayers,
        string[] requestedTokens,
        out WmsLayer[] layers,
        out string? unresolvedToken)
    {
        layers = [];
        unresolvedToken = null;
        if (requestedTokens.Length == 0)
        {
            // V2 defaults to all accessible layers because publications have no visibility flag.
            layers = [.. accessibleLayers];
            return true;
        }

        if (requestedTokens is [var token])
        {
            layers = ResolveSingleWmsLayer(accessibleLayers, token);
            unresolvedToken = layers.Length == 0 ? token : null;
            return layers.Length != 0;
        }

        var byId = accessibleLayers.ToDictionary(static layer => layer.Identifier, StringComparer.Ordinal);
        var resolved = new WmsLayer[requestedTokens.Length];
        for (var i = 0; i < requestedTokens.Length; i++)
        {
            if (!byId.TryGetValue(requestedTokens[i], out resolved[i]))
            {
                unresolvedToken = requestedTokens[i];
                return false;
            }
        }

        layers = resolved;
        return true;
    }

    private readonly record struct WmsTemporalSelection(
        TemporalExtentHelpers.MetadataV2TemporalFieldSelection Fields,
        DateTimeOffset DefaultValue);

    private static async ValueTask<(TemporalFilter?[]? Filters, string[] Warnings, IResult? Error)> TryResolveWmsLayerTemporalFiltersAsync(
        HttpContext context,
        IQueryCollection query,
        WmsLayer[] layers,
        IFeatureReader featureReader,
        CancellationToken cancellationToken)
    {
        var (declaredWarnings, dimensionFault) = ReadDeclaredDimensionValues(query, layers);
        if (dimensionFault is not null)
        {
            return (null, [], CreateWmsServiceException(context, dimensionFault.Code, dimensionFault.Message));
        }

        WmsTemporalSelection?[]? temporalSelections = null;
        for (var i = 0; i < layers.Length; i++)
        {
            if (OgcClassicRasterSupport.IsRasterResource(layers[i].Resource) ||
                HasDeclaredTimeDimension(layers[i]) ||
                !TemporalExtentHelpers.TryResolveOptInTemporalFieldsV2(layers[i].Resource, out var selection))
            {
                continue;
            }

            // Match GetCapabilities for providers that do not support extent queries
            // (TryResolveTemporalRangeV2Async returns null on NotSupportedException),
            // while letting real query failures propagate to a 5xx service exception.
            var range = await ResolveTemporalRangeAsync(
                new WmsTemporalRangeRequest
                {
                    Context = context,
                    Layer = layers[i],
                    FeatureReader = featureReader,
                },
                cancellationToken).ConfigureAwait(false);
            if (range is { HasExtent: true, Min: not null, Max: DateTimeOffset defaultValue })
            {
                temporalSelections ??= new WmsTemporalSelection?[layers.Length];
                temporalSelections[i] = new WmsTemporalSelection(selection, defaultValue);
            }
        }

        // C.3.5 requires a dimension value to be ignored for an object that does
        // not have that dimension. This also means malformed TIME cannot turn a
        // request containing only static layers into an InvalidDimensionValue.
        if (temporalSelections is null)
        {
            return (null, declaredWarnings, null);
        }

        var timeParam = GetQueryValue(query, "TIME");
        var hasExplicitTime = !string.IsNullOrWhiteSpace(timeParam);
        DateTimeOffset? requestedStart;
        DateTimeOffset? requestedEnd;

        if (!hasExplicitTime)
        {
            requestedStart = null;
            requestedEnd = null;
        }
        else if (!OgcTemporalFilterParser.TryParseRange(timeParam, out requestedStart, out requestedEnd, out var parseError))
        {
            return (null, [], CreateWmsServiceException(
                context,
                "InvalidDimensionValue",
                parseError ?? "Invalid TIME parameter."));
        }

        List<string> warnings = [.. declaredWarnings];
        var temporalFilters = new TemporalFilter?[layers.Length];
        for (var i = 0; i < layers.Length; i++)
        {
            if (temporalSelections[i] is not { Fields: var selection, DefaultValue: var defaultValue })
            {
                // TIME is a request-wide parameter, but its dimension is not.
                // Leave this layer unfiltered when it has no advertised TIME.
                continue;
            }

            var layer = layers[i];
            var startFieldName = selection.StartFieldName;
            var startFieldType = ResolveTemporalPropertyType(layer.Resource, startFieldName);
            var effectiveStart = requestedStart;
            var effectiveEnd = requestedEnd;

            if (effectiveStart is null && effectiveEnd is null)
            {
                effectiveStart = defaultValue;
                effectiveEnd = defaultValue;
                warnings.Add(BuildWmsDefaultWarning("TIME", FormatWmsTimestamp(defaultValue), "ISO8601"));
            }

            if (hasExplicitTime && effectiveStart is DateTimeOffset instant && effectiveEnd == instant)
            {
                var nearestReader = await ResolveLayerReaderAsync(
                    context,
                    layer,
                    featureReader,
                    cancellationToken).ConfigureAwait(false);
                var nearest = await FindNearestWmsTemporalValueAsync(
                    nearestReader,
                    layer,
                    startFieldName,
                    selection.EndFieldName,
                    startFieldType,
                    instant,
                    cancellationToken).ConfigureAwait(false);
                if (nearest is DateTimeOffset nearestValue)
                {
                    if (nearestValue != instant)
                    {
                        warnings.Add(BuildWmsNearestWarning("TIME", FormatWmsTimestamp(nearestValue), "ISO8601"));
                    }

                    effectiveStart = nearestValue;
                    effectiveEnd = nearestValue;
                }
            }

            temporalFilters[i] = new TemporalFilter
            {
                PropertyName = startFieldName,
                PropertyType = startFieldType,
                EndPropertyName = selection.EndFieldName,
                Start = effectiveStart,
                End = effectiveEnd
            };
        }

        return (temporalFilters, [.. warnings.Distinct(StringComparer.Ordinal)], null);
    }

    private static async Task<DateTimeOffset?> FindNearestWmsTemporalValueAsync(
        IFeatureReader featureReader,
        WmsLayer layer,
        string fieldName,
        string? endFieldName,
        TemporalPropertyType propertyType,
        DateTimeOffset requested,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(endFieldName) &&
            await QueryWmsTemporalOverlapAsync(
                featureReader,
                layer,
                fieldName,
                endFieldName,
                propertyType,
                requested,
                cancellationToken).ConfigureAwait(false))
        {
            // An instant inside a row interval is already a valid value for the
            // advertised dimension. Do not replace it with the row's start.
            return requested;
        }

        var before = await QueryNearestWmsTemporalValueAsync(
            featureReader, layer, fieldName, propertyType, requested, ascending: false, cancellationToken).ConfigureAwait(false);
        var after = await QueryNearestWmsTemporalValueAsync(
            featureReader, layer, fieldName, propertyType, requested, ascending: true, cancellationToken).ConfigureAwait(false);

        if (before is null)
        {
            return after;
        }

        if (after is null)
        {
            return before;
        }

        return requested - before.Value <= after.Value - requested ? before : after;
    }

    private static async Task<bool> QueryWmsTemporalOverlapAsync(
        IFeatureReader featureReader,
        WmsLayer layer,
        string fieldName,
        string endFieldName,
        TemporalPropertyType propertyType,
        DateTimeOffset requested,
        CancellationToken cancellationToken)
    {
        var result = await layer.ReadFirstFeatureAsync(
            featureReader,
            new FeatureQuery
            {
                OutFields = [fieldName],
                ExcludeGeometry = true,
                TemporalFilter = new TemporalFilter
                {
                    PropertyName = fieldName,
                    PropertyType = propertyType,
                    EndPropertyName = endFieldName,
                    Start = requested,
                    End = requested
                },
                Limit = 1
            },
            cancellationToken).ConfigureAwait(false);
        return result.HasValue;
    }

    private static async Task<DateTimeOffset?> QueryNearestWmsTemporalValueAsync(
        IFeatureReader featureReader,
        WmsLayer layer,
        string fieldName,
        TemporalPropertyType propertyType,
        DateTimeOffset requested,
        bool ascending,
        CancellationToken cancellationToken)
    {
        var temporalFilter = new TemporalFilter
        {
            PropertyName = fieldName,
            PropertyType = propertyType,
            Start = ascending ? requested : null,
            End = ascending ? null : requested
        };
        var query = new FeatureQuery
        {
            OutFields = [fieldName],
            ExcludeGeometry = true,
            TemporalFilter = temporalFilter,
            OrderBy = [new OrderByClause(fieldName, ascending, propertyType == TemporalPropertyType.Date
                ? MetadataV2FieldType.Date
                : MetadataV2FieldType.DateTime)],
            Limit = 1
        };

        var result = await layer.ReadFirstFeatureAsync(featureReader, query, cancellationToken).ConfigureAwait(false);
        if (result is not { } feature || !feature.Attributes.TryGetValue(fieldName, out var rawValue))
        {
            return null;
        }

        return TryConvertWmsTemporalValue(rawValue, propertyType, out var value) ? value : null;
    }

    private static bool TryConvertWmsTemporalValue(object? rawValue, TemporalPropertyType propertyType, out DateTimeOffset value)
    {
        switch (rawValue)
        {
            case DateTimeOffset dateTimeOffset:
                value = dateTimeOffset.ToUniversalTime();
                return true;
            case DateTime dateTime:
                value = new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc));
                return true;
            case DateOnly dateOnly:
                value = new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                return true;
            case JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.String:
                return TryConvertWmsTemporalValue(jsonElement.GetString(), propertyType, out value);
            case string text when propertyType == TemporalPropertyType.Date &&
                                 DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date):
                value = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                return true;
            case string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed):
                value = parsed;
                return true;
            case long milliseconds when milliseconds >= MinUnixTimeMilliseconds && milliseconds <= MaxUnixTimeMilliseconds:
                value = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
                return true;
            case long:
                value = default;
                return false;
            case int milliseconds:
                value = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
                return true;
            default:
                value = default;
                return false;
        }
    }

    private static TemporalPropertyType ResolveTemporalPropertyType(MetadataV2Object resource, string fieldName)
    {
        var field = resource.SchemaFields.FirstOrDefault(f =>
            string.Equals(f.Name, fieldName, StringComparison.OrdinalIgnoreCase));
        return field?.Type == MetadataV2FieldType.Date
            ? TemporalPropertyType.Date
            : TemporalPropertyType.DateTime;
    }

    private static (SqlFragment?[]? Filters, IResult? Error) TryParseWmsLayerFilters(
        HttpContext context,
        IQueryCollection query,
        WmsLayer[] layers)
    {
        var filterParam = GetQueryValue(query, "FILTER");
        var cqlFilterParam = GetQueryValue(query, "CQL_FILTER");
        var hasFesFilter = !string.IsNullOrWhiteSpace(filterParam);
        var hasCqlFilter = !string.IsNullOrWhiteSpace(cqlFilterParam);

        if (!hasFesFilter && !hasCqlFilter)
        {
            return (null, null);
        }

        if (hasFesFilter && hasCqlFilter)
        {
            return (null, CreateWmsServiceException(context, "InvalidParameterValue",
                "FILTER and CQL_FILTER cannot be combined in the same request."));
        }

        if (hasCqlFilter)
        {
            return ParseWmsCqlLayerFilters(context, layers, cqlFilterParam!);
        }

        var filterTokens = SplitWmsFilterTokens(filterParam!);
        if (filterTokens.Length != 1 && filterTokens.Length != layers.Length)
        {
            return (null, CreateWmsServiceException(context, "InvalidParameterValue",
                $"FILTER must contain exactly 1 or {layers.Length.ToString(CultureInfo.InvariantCulture)} filter(s), separated by semicolons, matching the number of LAYERS."));
        }

        var filterExpressionService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var layerFilters = new SqlFragment?[layers.Length];

        for (var i = 0; i < layers.Length; i++)
        {
            var token = filterTokens.Length == 1 ? filterTokens[0] : filterTokens[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (OgcClassicRasterSupport.IsRasterResource(layers[i].Resource))
            {
                return (null, CreateWmsServiceException(context, "InvalidParameterValue",
                    "FILTER is not supported for raster layers."));
            }

            var (filter, error) = TranslateWmsLayerFilter(context, (filterExpressionService, layers[i].FilterFields), token);
            if (error is not null)
            {
                return (null, error);
            }

            layerFilters[i] = filter;
        }

        return (layerFilters, null);
    }

    internal static (SqlFragment? Filter, IResult? Error) TranslateWmsLayerFilter(
        HttpContext context,
        (IFilterExpressionService Service, OgcClassicFilterFields Fields) target,
        string token)
    {
        var publicResource = target.Fields.Resource;
        FilterExpression expression;
        try
        {
            // Per layer: one FILTER token can apply to several layers with different CRSs.
            var defaultSrid = publicResource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
            expression = Fes20Parser.ParseFilter(token, defaultSrid);
        }
        catch (Fes20ParseException ex)
        {
            return (null, CreateWmsServiceException(context, "InvalidParameterValue",
                Wfs20Handler.DescribeValidationFailure(ex)));
        }

        try
        {
            expression = WfsPropertyNameResolver.ResolveFilterProperties(expression, target.Fields, OgcClassicFilterSyntax.Fes);
            expression = target.Service.Normalize(expression, publicResource);
        }
        catch (ArgumentException)
        {
            return (null, CreateWmsServiceException(context, "InvalidParameterValue",
                "Invalid FILTER expression."));
        }

        if (!FilterExpressionHelpers.IsBooleanFilterExpression(expression))
        {
            return (null, CreateWmsServiceException(context, "InvalidParameterValue",
                "FILTER expression must be a boolean predicate."));
        }

        return TranslateWmsPredicate(context, target, expression);
    }

    private static (SqlFragment? Filter, IResult? Error) TranslateWmsPredicate(
        HttpContext context,
        (IFilterExpressionService Service, OgcClassicFilterFields Fields) target,
        FilterExpression expression)
    {
        var publicResource = target.Fields.Resource;
        var translation = target.Service.Translate(expression, publicResource);
        if (!translation.IsSuccess)
        {
            var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(WmsRequestHandlers));
            if (logger is not null)
            {
                OgcClassicLog.WmsFilterTranslationFailed(
                    logger,
                    publicResource.Metadata.Id,
                    translation.ErrorMessage ?? "translation failed");
            }

            return (null, CreateWmsServiceException(context, "InvalidParameterValue",
                "Invalid FILTER expression."));
        }

        return (translation.SqlFilter, null);
    }

    internal static bool TryParseWmsBbox(
        string? bbox,
        string normalizedCrs,
        string version,
        out SkiaMapRenderer.RenderExtent extent)
    {
        extent = default;
        if (string.IsNullOrWhiteSpace(bbox))
        {
            return false;
        }

        if (!SpatialReferenceHelpers.TryParseCrsDefinition(normalizedCrs, out var crsDefinition))
        {
            return false;
        }

        // WMS requires strictly increasing BBOX ordinates, including for geographic
        // CRSes. A box may reach past the CRS domain by any distance: that part of the
        // map is blank.
        if (bbox.Length > RasterParsingHelpers.MaxBboxLength ||
            RasterParsingHelpers.ReadBoundingBox(
                BoundingBoxOrdinates.Parse(bbox),
                ResolveWmsBboxAxisOrder(version, crsDefinition.AxisOrder)) is not { } box ||
            !IsIncreasingBox(box))
        {
            return false;
        }

        extent = new SkiaMapRenderer.RenderExtent(box.MinX, box.MinY, box.MaxX, box.MaxY);
        return true;
    }

    private static bool IsIncreasingBox(BoundingBox box)
    {
        var (width, height) = (box.MaxX - box.MinX, box.MaxY - box.MinY);
        return width > 0 && height > 0 && double.IsFinite(width) && double.IsFinite(height);
    }

    internal static bool TryParseWmsCrs(string? crs, out int srid, out string normalizedCrs)
    {
        srid = 0;
        normalizedCrs = string.Empty;
        if (string.IsNullOrWhiteSpace(crs))
        {
            return false;
        }

        var trimmed = crs.Trim();
        normalizedCrs = trimmed.ToUpperInvariant();
        if (CrsIdentifier.IsCrs84(trimmed))
        {
            srid = 4326;
            normalizedCrs = "CRS:84";
            return true;
        }

        if (trimmed.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
        {
            var code = trimmed["EPSG:".Length..];
            if (int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                srid = parsed;
                normalizedCrs = $"EPSG:{parsed.ToString(CultureInfo.InvariantCulture)}";
                return true;
            }
        }

        var fallback = TryParseSrid(trimmed);
        if (fallback.HasValue)
        {
            srid = fallback.Value;
            normalizedCrs = $"EPSG:{srid.ToString(CultureInfo.InvariantCulture)}";
            return true;
        }

        return false;
    }

    private static bool IsSupportedWmsVersion(string version)
    {
        return string.Equals(version, Wms13Version, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(version, Wms111Version, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetRequestedWmsVersion(IQueryCollection query)
    {
        var version = GetQueryValue(query, "VERSION");
        return string.IsNullOrWhiteSpace(version)
            ? GetQueryValue(query, "WMTVER")
            : version;
    }

    private static bool TryGetRequiredWmsVersion(IQueryCollection query, out string version)
    {
        version = GetRequestedWmsVersion(query) ?? string.Empty;
        return !string.IsNullOrWhiteSpace(version);
    }

    private static string? NormalizeWmsRequestType(string? requestType)
    {
        if (string.Equals(requestType, "capabilities", StringComparison.OrdinalIgnoreCase))
        {
            return "GetCapabilities";
        }

        if (string.Equals(requestType, "map", StringComparison.OrdinalIgnoreCase))
        {
            return "GetMap";
        }

        if (string.Equals(requestType, "feature_info", StringComparison.OrdinalIgnoreCase))
        {
            return "GetFeatureInfo";
        }

        return requestType;
    }

    private static bool TryNegotiateWmsCapabilitiesVersion(string? requestedVersion, out string negotiatedVersion)
    {
        if (string.IsNullOrWhiteSpace(requestedVersion))
        {
            negotiatedVersion = Wms13Version;
            return true;
        }

        var trimmed = requestedVersion.Trim();
        if (IsSupportedWmsVersion(trimmed))
        {
            negotiatedVersion = trimmed;
            return true;
        }

        // WMS version values have exactly three numeric components (x.y.z); shapes
        // like "1.2" or "1.2.3.4" are InvalidParameterValue, not negotiable inputs.
        if (!Version.TryParse(trimmed, out var parsedVersion) ||
            parsedVersion.Build < 0 ||
            parsedVersion.Revision >= 0)
        {
            negotiatedVersion = string.Empty;
            return false;
        }

        negotiatedVersion = parsedVersion < _wms13SemanticVersion
            ? Wms111Version
            : Wms13Version;
        return true;
    }

    private static bool IsWms111Version(string? version)
        => string.Equals(version, Wms111Version, StringComparison.OrdinalIgnoreCase);

    private static AxisOrder ResolveWmsBboxAxisOrder(string version, AxisOrder defaultAxisOrder)
    {
        // WMS 1.1.1 (OGC 01-068r3 §7.2.3.3) defines BBOX as minx,miny,maxx,maxy in
        // x,y (east,north) order for ALL SRS; the geographic lat/lon axis flip was
        // introduced in WMS 1.3.0.
        if (IsWms111Version(version))
        {
            return AxisOrder.EastNorth;
        }

        return defaultAxisOrder;
    }

    private static bool DoesExtentIntersectCrsBounds(SkiaMapRenderer.RenderExtent extent, string normalizedCrs)
    {
        if (string.Equals(normalizedCrs, "CRS:84", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalizedCrs, "EPSG:4326", StringComparison.OrdinalIgnoreCase))
        {
            var longitudeIntersects = extent.MinX < 180 && extent.MaxX > -180;
            var latitudeIntersects = extent.MinY < 90 && extent.MaxY > -90;
            return longitudeIntersects && latitudeIntersects;
        }

        if (string.Equals(normalizedCrs, "EPSG:3857", StringComparison.OrdinalIgnoreCase))
        {
            return extent.MinX < WmsWebMercatorMax && extent.MaxX > -WmsWebMercatorMax &&
                   extent.MinY < WmsWebMercatorMax && extent.MaxY > -WmsWebMercatorMax;
        }

        return true;
    }

    private static bool TryNormalizeWmsMapFormat(string value, out string imageFormat, out string contentType)
    {
        (imageFormat, contentType) = value.Trim().ToLowerInvariant() switch
        {
            "image/png" or "png" => ("png", "image/png"),
            "image/png8" or "png8" or "image/png; mode=8bit" or "image/png;mode=8bit" => ("png8", "image/png"),
            "image/jpeg" or "image/jpg" or "jpeg" or "jpg" => ("jpg", "image/jpeg"),
            "image/webp" or "webp" => ("webp", "image/webp"),
            _ => (string.Empty, string.Empty)
        };
        return imageFormat.Length > 0;
    }

    private static bool IsSupportedWmsExceptionFormat(string? exceptionsValue)
    {
        if (string.IsNullOrWhiteSpace(exceptionsValue))
        {
            return true;
        }

        return IsSupportedWmsXmlExceptionFormat(exceptionsValue) ||
               IsWmsImageExceptionFormat(exceptionsValue);
    }

    private static bool IsSupportedWmsXmlExceptionFormat(string? exceptionsValue)
    {
        if (string.IsNullOrWhiteSpace(exceptionsValue))
        {
            return true;
        }

        return string.Equals(exceptionsValue, "XML", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(exceptionsValue, "text/xml", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(exceptionsValue, "application/xml", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(exceptionsValue, WmsSeXmlExceptionMimeType, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWmsImageExceptionFormat(string? exceptionsValue)
        => string.Equals(exceptionsValue, "application/vnd.ogc.se_inimage", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(exceptionsValue, "application/vnd.ogc.se_blank", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(exceptionsValue, "INIMAGE", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(exceptionsValue, "BLANK", StringComparison.OrdinalIgnoreCase);

    private static string[] GetWmsCapabilitiesMediaTypes(string version)
        => IsWms111Version(version) ? _wms111CapabilitiesMediaTypes : _wms13CapabilitiesMediaTypes;

    // The Content-Type Results.Content(xml, capabilitiesMimeType, Encoding.UTF8) set for this version.
    private static string GetWmsCapabilitiesUtf8ContentType(string version)
        => IsWms111Version(version) ? Wms111CapabilitiesUtf8ContentType : WmsCapabilitiesUtf8ContentType;

    private static string GetWmsExceptionMimeType(string? exceptionsValue, string? version)
        => WmsServiceExceptionReport.GetMimeType(exceptionsValue, version);

    private static bool TryParseWmsTransparent(string? value, out bool transparent)
    {
        transparent = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (string.Equals(value, "TRUE", StringComparison.OrdinalIgnoreCase))
        {
            transparent = true;
            return true;
        }

        if (string.Equals(value, "FALSE", StringComparison.OrdinalIgnoreCase))
        {
            transparent = false;
            return true;
        }

        return false;
    }

    private static bool TryParseWmsBackgroundColor(string value, out SKColor color)
    {
        color = SKColors.White;
        var normalized = value.Trim();
        if (normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[2..];
        }
        else if (normalized.StartsWith('#'))
        {
            normalized = normalized[1..];
        }

        if (normalized.Length != 6 ||
            !int.TryParse(normalized, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            return false;
        }

        color = new SKColor(
            (byte)((rgb >> 16) & 0xFF),
            (byte)((rgb >> 8) & 0xFF),
            (byte)(rgb & 0xFF),
            255);
        return true;
    }

    private static bool TryParseCsvTokens(string value, bool allowEmptyTokens, out string[] tokens)
    {
        tokens = [];
        var split = value.Split(',', StringSplitOptions.TrimEntries);
        if (split.Length == 0)
        {
            return false;
        }

        if (!allowEmptyTokens)
        {
            if (split.Any(string.IsNullOrWhiteSpace))
            {
                return false;
            }

            tokens = split;
            return true;
        }

        tokens = split;
        return true;
    }

    private static bool ValidateWmsStyles(string stylesValue, int layerCount, out string error)
    {
        error = string.Empty;
        if (stylesValue.Length == 0)
        {
            return true;
        }

        if (!TryParseCsvTokens(stylesValue, allowEmptyTokens: true, out var styleTokens))
        {
            error = "Invalid STYLES parameter.";
            return false;
        }

        if (styleTokens.Length != layerCount)
        {
            error = "STYLES must provide one style token per layer (use empty values for default styles).";
            return false;
        }

        foreach (var token in styleTokens)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (!string.Equals(token, "default", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Style '{token}' is not defined.";
                return false;
            }
        }

        return true;
    }

    private static string[] SplitWmsFilterTokens(string filterParam)
    {
        var tokens = new List<string>();
        int depth = 0;
        int start = 0;
        bool inTag = false;
        bool isClosingTag = false;

        for (int i = 0; i < filterParam.Length; i++)
        {
            char c = filterParam[i];

            switch (c)
            {
                case '<' when !inTag:
                    // Skip XML comments <!-- ... --> without incrementing depth.
                    if (i + 3 < filterParam.Length &&
                        filterParam[i + 1] == '!' &&
                        filterParam[i + 2] == '-' &&
                        filterParam[i + 3] == '-')
                    {
                        var commentEnd = filterParam.IndexOf("-->", i + 4, StringComparison.Ordinal);
                        // advance past --> when found, otherwise skip the malformed tail to the end.
                        i = commentEnd >= 0 ? commentEnd + 2 : filterParam.Length - 1;

                        break;
                    }

                    // Skip CDATA sections <![CDATA[ ... ]]> without incrementing depth.
                    if (i + 8 < filterParam.Length &&
                        filterParam[i + 1] == '!' &&
                        filterParam[i + 2] == '[' &&
                        filterParam[i + 3] == 'C' &&
                        filterParam[i + 4] == 'D' &&
                        filterParam[i + 5] == 'A' &&
                        filterParam[i + 6] == 'T' &&
                        filterParam[i + 7] == 'A' &&
                        filterParam[i + 8] == '[')
                    {
                        var cdataEnd = filterParam.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                        // advance past ]]> when found, otherwise skip the malformed tail to the end.
                        i = cdataEnd >= 0 ? cdataEnd + 2 : filterParam.Length - 1;

                        break;
                    }

                    inTag = true;
                    isClosingTag = i + 1 < filterParam.Length && filterParam[i + 1] == '/';
                    break;
                case '>' when inTag:
                    if (filterParam[i - 1] == '/' || filterParam[i - 1] == '?')
                    {
                        // Self-closing <.../> or processing instruction <?...?>: neutral depth
                    }
                    else if (isClosingTag)
                    {
                        depth--;
                    }
                    else
                    {
                        depth++;
                    }

                    inTag = false;
                    break;
                case ';' when depth == 0 && !inTag:
                    tokens.Add(filterParam[start..i]);
                    start = i + 1;
                    break;
            }
        }

        if (start <= filterParam.Length)
        {
            tokens.Add(filterParam[start..]);
        }

        return tokens.ToArray();
    }

    private static IResult CreateWmsServiceException(
        HttpContext? context,
        string code,
        string message,
        int statusCode = StatusCodes.Status400BadRequest)
    {
        if (context is not null)
        {
            context.RequestServices.GetService<RecentErrorBuffer>()?.RecordOgcException(
                context,
                new StandardErrorResponse(statusCode, code, message));
        }

        var exceptionsValue = context is null ? null : GetQueryValue(context.Request.Query, "EXCEPTIONS");
        var requestType = context is null ? null : NormalizeWmsRequestType(GetQueryValue(context.Request.Query, "REQUEST"));
        if (IsWmsImageExceptionFormat(exceptionsValue) &&
            string.Equals(requestType, "GetMap", StringComparison.OrdinalIgnoreCase))
        {
            if (context is not null)
            {
                SharedCacheResponse.DoNotShare(context);
            }

            return CreateWmsImageException(context, statusCode, $"{code}: {message}", exceptionsValue);
        }

        var version = context is null ? Wms13Version : GetRequestedWmsVersion(context.Request.Query);
        var xml = BuildWmsServiceExceptionReport(code, message, version);
        var contentType = GetWmsExceptionMimeType(exceptionsValue, version);
        // WMS 1.3.0 §7.3.3.4 describes the ServiceExceptionReport payload; it does
        // not require every failure to use HTTP 200. Preserve the caller's
        // protocol status so access, capacity, and server failures remain
        // observable to clients.
        return Results.Content(xml, contentType, Encoding.UTF8, statusCode);
    }

    private static WmsImageExceptionResult CreateWmsImageException(
        HttpContext? context,
        int statusCode,
        string errorText,
        string? exceptionsValue)
    {
        var query = context?.Request.Query;
        var imageFormat = "png";
        var contentType = "image/png";
        if (query is not null && TryNormalizeWmsMapFormat(GetQueryValue(query, "FORMAT") ?? string.Empty, out var requestedFormat, out var requestedContentType))
        {
            imageFormat = requestedFormat;
            contentType = requestedContentType;
        }

        var width = TryGetWmsExceptionImageDimension(query, "WIDTH");
        var height = TryGetWmsExceptionImageDimension(query, "HEIGHT");
        ArgumentNullException.ThrowIfNull(context);

        var isInImage = string.Equals(exceptionsValue, "application/vnd.ogc.se_inimage", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(exceptionsValue, "INIMAGE", StringComparison.OrdinalIgnoreCase);
        return new WmsImageExceptionResult(
            width,
            height,
            imageFormat,
            contentType,
            isInImage ? errorText : null,
            statusCode);
    }

    private sealed class WmsImageExceptionResult(
        int width,
        int height,
        string imageFormat,
        string contentType,
        string? drawnText,
        int errorCode) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var limiter = httpContext.RequestServices.GetService<RasterRenderCapacityLimiter>();
            RasterRenderCapacityLimiter.Lease? lease = null;
            if (limiter is not null)
            {
                lease = await limiter.TryAcquireAsync(
                    width,
                    height,
                    httpContext.RequestAborted).ConfigureAwait(false);
            }

            if (lease is null)
            {
                await WriteXmlFailureAsync(
                    httpContext,
                    StatusCodes.Status503ServiceUnavailable,
                    "NoApplicableCode",
                    RasterRenderCapacityLimiter.CapacityExceededMessage).ConfigureAwait(false);
                return;
            }

            await using (lease.ConfigureAwait(false))
            {
                using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
                if (surface is null)
                {
                    await WriteXmlFailureAsync(
                        httpContext,
                        StatusCodes.Status500InternalServerError,
                        "NoApplicableCode",
                        "Failed to allocate render surface.").ConfigureAwait(false);
                    return;
                }

                surface.Canvas.Clear(!string.Equals(imageFormat, "jpg", StringComparison.OrdinalIgnoreCase) ? SKColors.Transparent : SKColors.White);
                if (drawnText is not null)
                {
                    var textSize = Math.Max(12, Math.Min(width, height) / 12f);
                    using var paint = new SKPaint
                    {
                        Color = SKColors.Red,
                        IsAntialias = true
                    };
                    using var font = new SKFont(RenderingTypeface.Default, textSize);
                    surface.Canvas.DrawText(drawnText, 4, Math.Min(height - 4, font.Size + 4), SKTextAlign.Left, font, paint);
                }

                var bytes = SkiaMapRenderer.EncodeSurface(surface, imageFormat);
                ServedOutcome.RecordError(httpContext, errorCode, errorCode);
                httpContext.Response.StatusCode = StatusCodes.Status200OK;
                httpContext.Response.ContentType = contentType;
                httpContext.Response.ContentLength = bytes.Length;
                await httpContext.Response.Body.WriteAsync(bytes, httpContext.RequestAborted).ConfigureAwait(false);
            }
        }

        private static async Task WriteXmlFailureAsync(
            HttpContext context,
            int statusCode,
            string code,
            string message)
        {
            var xml = BuildWmsServiceExceptionReport(
                code,
                message,
                GetRequestedWmsVersion(context.Request.Query));
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = WmsXmlExceptionMimeType;
            await context.Response.WriteAsync(xml, Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static int TryGetWmsExceptionImageDimension(IQueryCollection? query, string name)
    {
        if (query is not null &&
            int.TryParse(GetQueryValue(query, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
            value > 0 && value <= WmsMaxImageDimension)
        {
            return value;
        }

        return 1;
    }

    private static string BuildWmsServiceExceptionReport(string code, string message, string? version)
        => WmsServiceExceptionReport.Build(code, message, version);

    private static string BuildWmsDefaultWarning(string parameter, string value, string units)
        => $"99 Default value used: {parameter}={value} {units}".TrimEnd();

    private static string BuildWmsNearestWarning(string parameter, string value, string units)
        => $"99 Nearest value used: {parameter}={value} {units}".TrimEnd();

    private static string FormatWmsTimestamp(DateTimeOffset value)
        => TemporalExtentHelpers.FormatOgcTemporalValue(value);

    private static void AppendWmsWarnings(HttpContext context, IEnumerable<string> warnings)
    {
        foreach (var warning in warnings)
        {
            context.Response.Headers.Append(WmsWarningHeaderName, warning);
        }
    }

    private sealed class WmsImageResult : IResult
    {
        private readonly IResult _innerResult;
        private readonly string _warningHeader;

        public WmsImageResult(byte[] imageBytes, string contentType, string warningHeader)
        {
            _innerResult = Results.Bytes(imageBytes, contentType);
            _warningHeader = warningHeader;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers[WmsWarningHeaderName] = _warningHeader;
            await _innerResult.ExecuteAsync(httpContext);
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using static Honua.Infrastructure.Helpers.DelimitedParameterHelpers;
using Honua.Protocols.GeoServices.FeatureServer.Services;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private const string InvalidFindRequestMessage = "Invalid find request parameters.";

    // Upper bound on rows scanned per layer when the search text cannot be pushed
    // into SQL (unusual field names, provider translation failure). Without it a
    // find request that matches nothing reads the entire table through the server.
    private const int MaxFindScannedRowsPerLayer = 10_000;

    private sealed record FindLayerDescriptor(
        int PublicLayerId,
        int StorageLayerId,
        string Name,
        MetadataV2Object Resource,
        string? DefinitionExpression)
    {
        public required MetadataV2ServiceLayerTriple Source { get; init; }
    }

    private static async Task<IResult> HandleFind(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Honua.Server.MapServerEndpoints");
        using var scope = HonuaTelemetryScope.StartFeature(
            "find",
            HonuaTelemetry.Protocols.MapServer,
            "*");
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "find");

        try
        {
            var earlyServiceError = await TryValidateMapServerServiceAsync(serviceId, context);
            if (earlyServiceError is not null)
            {
                return earlyServiceError;
            }

            var (values, readError) = await TryReadMapServerRequestValuesAsync(context);
            if (values == null)
            {
                if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
            }

            var searchText = GetValue(values, "searchText");
            if (string.IsNullOrWhiteSpace(searchText))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "searchText parameter is required.");
            }

            var layersParam = GetValue(values, "layers");
            if (string.IsNullOrWhiteSpace(layersParam))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "layers parameter is required.");
            }

            if (HasEmptyCommaSeparatedToken(layersParam))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "layers parameter must specify at least one layer id.");
            }

            if (HasNonIntegerLayerToken(layersParam))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "layers parameter must contain integer layer ids.");
            }

            var containsValue = GetValue(values, "contains");
            var contains = string.IsNullOrWhiteSpace(containsValue) ||
                           !string.Equals(containsValue, "false", StringComparison.OrdinalIgnoreCase);

            var searchFieldsParam = GetValue(values, "searchFields");
            if (HasEmptyCommaSeparatedToken(searchFieldsParam))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "searchFields parameter contains an empty field name.");
            }

            var srValue = GetValue(values, "sr");
            var layerDefsValue = GetValue(values, "layerDefs");
            var returnGeometry = !string.Equals(GetValue(values, "returnGeometry"), "false", StringComparison.OrdinalIgnoreCase);
            var responseFormat = GetValue(values, "f") ?? "json";

            if (!string.Equals(responseFormat, "json", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(responseFormat, "pjson", StringComparison.OrdinalIgnoreCase))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Output format '{responseFormat}' is not supported.");
            }

            var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
            var serviceResult = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
                resourceValidator,
                serviceId,
                ServiceProtocols.MapServer,
                context,
                cancellationToken: cancellationToken);
            if (!serviceResult.IsValid)
            {
                return serviceResult.ErrorResult!;
            }

            var service = serviceResult.Service!;
            var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var publishedLayers = ResolveFindPublishedLayers(snapshot, service, context);

            var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
            if (!TryParseLayerDefs(layerDefsValue, queryValidator, out var layerDefs, out var layerDefsError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    layerDefsError ?? "Invalid layerDefs parameter.");
            }

            var dynamicLayerResolver = CreateDynamicLayerSourceResolver(
                context,
                snapshot,
                publishedLayers.Select(static layer => new DynamicLayerCandidate(layer.PublicLayerId, layer.Resource)));
            if (!TryParseDynamicLayers(GetValue(values, "dynamicLayers"), dynamicLayerResolver, queryValidator, out var dynamicLayers, out var dynamicLayersError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    dynamicLayersError ?? "Invalid dynamicLayers parameter.");
            }

            scope.WithTag(HonuaTelemetry.Tags.LayerId, layersParam.Trim());

            var requestedLayerIds = ParseLayerIds(layersParam);
            if (requestedLayerIds.Count == 0)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "layers parameter must specify at least one layer id.");
            }

            var searchFieldNames = ParseSearchFields(searchFieldsParam);

            if (!TryResolveMapServerRequestSrid(
                    srValue,
                    geometryLatestWkid: null,
                    geometryWkid: null,
                    service.SpatialReference?.ResolveSrid() ?? SpatialReference.WGS84.Wkid,
                    out var outputSrid,
                    out var srError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, srError ?? "Invalid sr parameter.");
            }

            MapServerLog.FindRequested(logger, serviceId, searchText);
            var stopwatch = Stopwatch.StartNew();

            var geometryConverter = context.RequestServices.GetRequiredService<IGeometryConverter>();
            var filterExpressionService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
            var fieldMaskSource = context.RequestServices.GetService<IFieldMaskSource>();
            var maxFindResults = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Query.MaxRecordCount;

            var results = new List<FindResult>();

            var findLayers = ResolveFindLayers(publishedLayers, requestedLayerIds, dynamicLayers);
            var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
                context,
                findLayers.Select(static entry => entry.Resource),
                service,
                AuthorizationOperation.Query,
                cancellationToken).ConfigureAwait(false);
            var accessError = access.RequireAny(findLayers.Select(static entry => entry.Resource));
            if (accessError != null)
            {
                return accessError;
            }

            foreach (var layer in findLayers)
            {
                if (results.Count >= maxFindResults)
                {
                    break;
                }

                if (!access.IsAccessible(layer.Resource))
                {
                    continue;
                }

                var maskedFields = await ResolveFindMaskedFieldsAsync(
                    fieldMaskSource, layer.Resource, cancellationToken).ConfigureAwait(false);
                // An omitted searchFields searches every public string field except those
                // masked for this caller. Naming a masked field explicitly is a 400: the
                // store would otherwise reject the whole request.
                if (searchFieldNames is { Count: > 0 } &&
                    TryFindExplicitMaskedSearchField(layer.Resource, searchFieldNames, maskedFields, out var maskedSearchField))
                {
                    return StandardErrorHelpers.CreateBadRequest(
                        context,
                        $"Field '{maskedSearchField}' is not available for search.");
                }

                var fieldsToSearch = ResolveSearchFields(layer.Resource, searchFieldNames, maskedFields);
                if (fieldsToSearch.Length == 0)
                {
                    continue;
                }

                layerDefs.TryGetValue(layer.PublicLayerId, out var rawLayerDef);
                var layerDef = CombineDefinitionExpressions(layer.DefinitionExpression, rawLayerDef);

                var objectIdField = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(layer.Resource);
                var displayField = ResolveDisplayField(layer.Resource, objectIdField);
                // esriFieldTypeDate attributes must serialize as epoch-ms integers uniformly,
                // matching the MapServer identify and FeatureServer query paths (a date field
                // searched via searchFields would otherwise leak its raw stored shape).
                var temporalFieldTypes = GeoServicesFieldConventions.ResolveTemporalFieldTypes(layer.Resource);
                var hiddenFields = layer.Resource.HiddenSchemaFieldNames();

                var filterResolution = ResolveFindLayerFilter(
                    filterExpressionService,
                    layer.Resource,
                    new FindLayerFilterInput
                    {
                        LayerDef = layerDef,
                        FieldsToSearch = fieldsToSearch,
                        SearchText = searchText,
                        Contains = contains
                    });
                if (!filterResolution.IsSuccess)
                {
                    return StandardErrorHelpers.CreateBadRequest(
                        context,
                        filterResolution.Error ?? "Invalid filter parameter.");
                }

                var layerSqlFilter = filterResolution.SqlFilter;
                var searchPushedDown = filterResolution.SearchPushedDown;

                var pageSize = Math.Clamp(Math.Max(maxFindResults * 10, 50), 50, 500);
                var offset = 0;
                var stableOrderField = layer.Resource.FindPrimaryIdField();
                ImmutableArray<OrderByClause> stableOrderBy =
                    [new OrderByClause(stableOrderField?.Name ?? objectIdField, ascending: true, stableOrderField?.Type)];

                var featureReader = await ResolveLayerReaderAsync(context, layer.Source, cancellationToken);
                while (results.Count < maxFindResults)
                {
                    var featureQuery = new FeatureQuery
                    {
                        SpatialReferenceSrid = layer.Resource.ReadSrid() ?? SpatialReference.WGS84.Wkid,
                        OutputSrid = outputSrid,
                        Limit = pageSize,
                        Offset = offset,
                        OrderBy = stableOrderBy,
                        SqlFilter = layerSqlFilter
                    };

                    var queryResult = await featureReader.QueryAsync(layer.StorageLayerId, featureQuery, cancellationToken);
                    if (queryResult.Items.Length == 0)
                    {
                        break;
                    }

                    foreach (var feature in queryResult.Items)
                    {
                        var attributes = new Dictionary<string, object?>();
                        foreach (var kvp in feature.Attributes)
                        {
                            if (!IsPublicAttribute(kvp.Key, hiddenFields) || maskedFields.Contains(kvp.Key))
                            {
                                continue;
                            }

                            attributes[kvp.Key] = GeoServicesAttributeProjection.ToEsriValue(kvp.Value);
                        }

                        GeoServicesFieldConventions.CoerceTemporalAttributes(attributes, temporalFieldTypes);

                        object? geometryResult = null;
                        if (returnGeometry && feature.Geometry != null)
                        {
                            try
                            {
                                geometryResult = geometryConverter.ConvertWkbToGeoServicesGeometry(feature.Geometry, outputSrid);
                            }
                            catch (ArgumentException)
                            {
                                geometryResult = null;
                            }
                        }

                        var displayValue = GetDisplayFieldValue(feature, displayField);
                        foreach (var field in fieldsToSearch)
                        {
                            if (!TryMatchSearchField(feature, field, searchText, contains))
                            {
                                continue;
                            }

                            results.Add(new FindResult
                            {
                                LayerId = layer.PublicLayerId,
                                LayerName = layer.Name,
                                DisplayFieldName = displayField,
                                FoundFieldName = field.Name,
                                Value = displayValue,
                                Attributes = attributes,
                                GeometryType = HasFindGeometry(layer.Resource) ? MapGeometryTypeToEsri(layer.Resource.ReadGeometryType()) : null,
                                Geometry = geometryResult
                            });

                            if (results.Count >= maxFindResults)
                            {
                                break;
                            }
                        }

                        if (results.Count >= maxFindResults)
                        {
                            break;
                        }
                    }

                    if (queryResult.Items.Length < pageSize)
                    {
                        break;
                    }

                    offset += queryResult.Items.Length;
                    if (!searchPushedDown && offset >= MaxFindScannedRowsPerLayer)
                    {
                        break;
                    }
                }
            }

            MapServerLog.FindCompleted(logger, serviceId, results.Count);
            stopwatch.Stop();
            scope.SetSuccess(results.Count);
            scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);

            var response = new FindResponse { Results = [.. results] };
            return Results.Json(response, MapServerJsonContext.Default.FindResponse, contentType: "application/json");
        }
        catch (ArgumentException ex)
        {
            MapServerLog.FindFailed(logger, serviceId, ex.Message, ex);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateBadRequest(context, InvalidFindRequestMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MapServerLog.FindFailed(logger, serviceId, ex.Message, ex);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "MapServer find failed.");
        }
    }

    private static FindLayerDescriptor[] ResolveFindPublishedLayers(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        HttpContext context)
    {
        var descriptors = new List<FindLayerDescriptor>();
        foreach (var publication in MapServerPublicationResolver.ResolveLayerPublications(snapshot, service, TenantScopeHelpers.ResolveRequestTenantId(context)))
        {
            if (publication.LayerIndex is not int publicLayerId)
            {
                continue;
            }

            var resource = snapshot.ResolveResource(publication);
            if (resource is null)
            {
                continue;
            }

            var storageLayerId = snapshot.ResolveStorageLayerId(publication)
                ?? snapshot.ResolveStorageLayerId(resource)
                ?? publicLayerId;
            var layerName = string.IsNullOrWhiteSpace(resource.Metadata.Name)
                ? publication.Metadata.Name
                : resource.Metadata.Name;

            descriptors.Add(new FindLayerDescriptor(
                publicLayerId,
                storageLayerId,
                string.IsNullOrWhiteSpace(layerName)
                    ? publicLayerId.ToString(CultureInfo.InvariantCulture)
                    : layerName,
                resource,
                null)
            {
                Source = new MetadataV2ServiceLayerTriple(service, publication, resource)
                {
                    StorageLayerId = storageLayerId,
                    Snapshot = snapshot
                }
            });
        }

        return [.. descriptors.OrderBy(static layer => layer.PublicLayerId)];
    }

    private static HashSet<string>? ParseSearchFields(string? searchFieldsParam)
    {
        if (string.IsNullOrWhiteSpace(searchFieldsParam))
        {
            return null;
        }

        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in searchFieldsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            fields.Add(part);
        }

        return fields.Count > 0 ? fields : null;
    }

    private static bool HasNonIntegerLayerToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Split(',', StringSplitOptions.None)
            .Select(token => token.Trim())
            .Where(trimmed => trimmed.Length > 0)
            .Any(trimmed => !int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
    }

    // Publisher-hidden fields are never searched, and when searchFields is omitted the caller's masked fields are dropped too, so a match cannot disclose a hidden value.
    private static MetadataV2Field[] ResolveSearchFields(
        MetadataV2Object resource,
        HashSet<string>? requestedFields,
        HashSet<string> maskedFields)
    {
        if (requestedFields is { Count: > 0 })
        {
            return resource.VisibleSchemaFields()
                .Where(f => f.Type == MetadataV2FieldType.String && requestedFields.Contains(f.Name))
                .ToArray();
        }

        return resource.VisibleSchemaFields()
            .Where(f => f.Type == MetadataV2FieldType.String && !maskedFields.Contains(f.Name))
            .ToArray();
    }

    private static async Task<HashSet<string>> ResolveFindMaskedFieldsAsync(
        IFieldMaskSource? fieldMaskSource,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        if (fieldMaskSource is null)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var masked = await fieldMaskSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
        return masked.IsDefaultOrEmpty
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : masked.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryFindExplicitMaskedSearchField(
        MetadataV2Object resource,
        HashSet<string> requestedFields,
        HashSet<string> maskedFields,
        out string fieldName)
    {
        foreach (var field in resource.SchemaFields)
        {
            if (field.Hidden || !requestedFields.Contains(field.Name) || !maskedFields.Contains(field.Name))
            {
                continue;
            }

            fieldName = field.Name;
            return true;
        }

        fieldName = string.Empty;
        return false;
    }

    private static List<FindLayerDescriptor> ResolveFindLayers(
        IReadOnlyList<FindLayerDescriptor> publishedLayers,
        HashSet<int> requestedLayerIds,
        IReadOnlyList<DynamicLayerDefinition> dynamicLayers)
    {
        if (dynamicLayers.Count > 0)
        {
            var layerLookup = publishedLayers.ToDictionary(static layer => layer.PublicLayerId);
            var result = new List<FindLayerDescriptor>();

            foreach (var dl in dynamicLayers)
            {
                if (!requestedLayerIds.Contains(dl.Id))
                {
                    continue;
                }

                if (!layerLookup.TryGetValue(dl.MapLayerId, out var layer))
                {
                    continue;
                }

                result.Add(layer with { DefinitionExpression = dl.DefinitionExpression });
            }

            return result;
        }

        return publishedLayers
            .Where(l => requestedLayerIds.Contains(l.PublicLayerId))
            .ToList();
    }

    private static string EscapeSqlStringLiteral(string value)
        => value.Replace("'", "''", StringComparison.Ordinal);

    private static string EscapeLikeWildcards(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string? BuildFindSearchWhereClause(
        MetadataV2Field[] fieldsToSearch,
        string searchText,
        bool contains)
    {
        if (fieldsToSearch.Any(static field => !IsPlainSqlIdentifier(field.Name)))
        {
            return null;
        }

        var literal = EscapeSqlStringLiteral(searchText);
        var conditions = fieldsToSearch.Select(field => contains
            ? $"UPPER({field.Name}) LIKE UPPER('%{EscapeLikeWildcards(literal)}%')"
            : $"UPPER({field.Name}) = UPPER('{literal}')");
        return $"({string.Join(" OR ", conditions)})";
    }

    private static bool IsPlainSqlIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name) || (!char.IsAsciiLetter(name[0]) && name[0] != '_'))
        {
            return false;
        }

        foreach (var ch in name.AsSpan(1))
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '_')
            {
                return false;
            }
        }

        return true;
    }

    private static FindLayerFilterResult ResolveFindLayerFilter(
        IFilterExpressionService filterExpressionService,
        MetadataV2Object resource,
        FindLayerFilterInput input)
    {
        SqlFragment? layerSqlFilter = null;
        if (!string.IsNullOrWhiteSpace(input.LayerDef))
        {
            var layerTranslation = TranslateFindFilter(filterExpressionService, resource, input.LayerDef);
            if (!layerTranslation.IsSuccess)
            {
                return new FindLayerFilterResult { IsSuccess = false, Error = layerTranslation.Error };
            }

            layerSqlFilter = layerTranslation.SqlFilter;
        }

        // Push the search text into SQL when translatable; otherwise fall back to a capped in-memory scan.
        var searchWhere = BuildFindSearchWhereClause(input.FieldsToSearch, input.SearchText, input.Contains);
        if (searchWhere is not null)
        {
            var combined = TranslateFindFilter(
                filterExpressionService,
                resource,
                CombineDefinitionExpressions(input.LayerDef, searchWhere)!);
            if (combined.IsSuccess)
            {
                return new FindLayerFilterResult { IsSuccess = true, SqlFilter = combined.SqlFilter, SearchPushedDown = true };
            }
        }

        return new FindLayerFilterResult { IsSuccess = true, SqlFilter = layerSqlFilter, SearchPushedDown = false };
    }

    private readonly record struct FindLayerFilterInput
    {
        public string? LayerDef { get; init; }
        public required MetadataV2Field[] FieldsToSearch { get; init; }
        public required string SearchText { get; init; }
        public bool Contains { get; init; }
    }

    private readonly record struct FindLayerFilterResult
    {
        public bool IsSuccess { get; init; }
        public SqlFragment? SqlFilter { get; init; }
        public bool SearchPushedDown { get; init; }
        public string? Error { get; init; }
    }

    internal static FindFilterTranslation TranslateFindFilter(
        IFilterExpressionService filterExpressionService,
        MetadataV2Object resource,
        string whereClause)
    {
        var parseResult = filterExpressionService.Parse(FilterLanguage.GeoServicesSql, whereClause);
        if (!parseResult.IsSuccess)
        {
            return new FindFilterTranslation { IsSuccess = false, Error = parseResult.ErrorMessage ?? "Invalid filter parameter." };
        }

        if (parseResult.Expression != null && !FilterExpressionHelpers.IsBooleanFilterExpression(parseResult.Expression))
        {
            return new FindFilterTranslation { IsSuccess = false, Error = "Invalid where clause." };
        }

        var translationResult = filterExpressionService.Translate(
            parseResult.Expression,
            resource.WithoutHiddenSchemaFields());
        if (!translationResult.IsSuccess)
        {
            return new FindFilterTranslation { IsSuccess = false, Error = translationResult.ErrorMessage ?? "Invalid filter parameter." };
        }

        return new FindFilterTranslation { IsSuccess = true, SqlFilter = translationResult.SqlFilter };
    }

    internal readonly record struct FindFilterTranslation
    {
        public bool IsSuccess { get; init; }
        public SqlFragment? SqlFilter { get; init; }
        public string? Error { get; init; }
    }

    private static bool TryMatchSearchField(
        Feature feature,
        MetadataV2Field field,
        string searchText,
        bool contains)
    {
        if (!TryGetAttributeValue(feature, field.Name, out var value) || value is null)
        {
            return false;
        }

        var actualText = value.ToString();
        if (string.IsNullOrEmpty(actualText))
        {
            return false;
        }

        return contains
            ? actualText.Contains(searchText, StringComparison.OrdinalIgnoreCase)
            : string.Equals(actualText, searchText, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetAttributeValue(Feature feature, string fieldName, out object? value)
    {
        if (feature.Attributes.TryGetValue(fieldName, out value))
        {
            return true;
        }

        foreach (var attribute in feature.Attributes.Where(attribute => string.Equals(attribute.Key, fieldName, StringComparison.OrdinalIgnoreCase)))
        {
            value = attribute.Value;
            return true;
        }

        value = null;
        return false;
    }

    private static bool HasFindGeometry(MetadataV2Object resource)
    {
        var geometryType = resource.ReadGeometryType();
        return geometryType != MetadataV2GeometryType.None ||
               resource.FindPrimaryGeometryField() is not null;
    }

    private static string? MapGeometryTypeToEsri(MetadataV2GeometryType geometryType)
    {
        return geometryType switch
        {
            MetadataV2GeometryType.Point => "esriGeometryPoint",
            MetadataV2GeometryType.MultiPoint => "esriGeometryMultipoint",
            MetadataV2GeometryType.LineString or
            MetadataV2GeometryType.MultiLineString => "esriGeometryPolyline",
            MetadataV2GeometryType.Polygon or
            MetadataV2GeometryType.MultiPolygon => "esriGeometryPolygon",
            _ => null
        };
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.ServiceDefaults;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    public async Task<IResult> HandleGetPropertyValueAsync(
        HttpContext context,
        string? typeNames,
        string? valueReference,
        bool valueReferenceSpecified,
        string? outputFormat,
        string? count,
        string? startIndex,
        string? bbox,
        string? filter,
        string? resourceId,
        string? srsName,
        string? sortBy = null,
        string? resultType = null,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "wfs20.get_property_value", ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Wfs20);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.GetPropertyValue);
        activity?.SetTag("wfs.type_names", typeNames ?? "ALL");
        activity?.SetTag("wfs.value_reference", valueReference ?? "unknown");

        if (!valueReferenceSpecified)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "Missing required 'valueReference' parameter for GetPropertyValue.",
                "valueReference");
        }

        if (string.IsNullOrWhiteSpace(valueReference))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                "The 'valueReference' parameter must not be empty for GetPropertyValue.",
                "valueReference");
        }

        if (!Wfs20Utilities.TryNormalizeResultType(resultType, out var normalizedResultType))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Invalid RESULTTYPE parameter '{resultType}'. Supported values are 'results' and 'hits'.",
                "resultType");
        }

        var isHitsRequest = string.Equals(normalizedResultType, "hits", StringComparison.OrdinalIgnoreCase);

        var normalizedOutputFormat = Wfs20Utilities.OutputFormats.NormalizeOutputFormat(outputFormat);
        if (!IsSupportedValueOutputFormat(normalizedOutputFormat))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Unsupported output format '{outputFormat}'. GetPropertyValue supports application/gml+xml, application/json, and application/geo+json.",
                "outputFormat");
        }

        var requestedTypes = Wfs20Utilities.ParseTypeNames(typeNames);
        if (!Wfs20Utilities.TryParseCount(count, Wfs20Utilities.ResolveLimits(context), out var maxFeatures))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Invalid COUNT parameter '{count}'. COUNT must be a non-negative integer.",
                "count");
        }

        if (!Wfs20Utilities.TryParseStartIndex(startIndex, out var offset))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Invalid STARTINDEX parameter '{startIndex}'. STARTINDEX must be a non-negative integer.",
                "startIndex");
        }

        Wfs20Log.GetPropertyValueRequested(_logger, valueReference, typeNames ?? "ALL");

        try
        {
            var publishedTypes = await GetPublishedFeatureTypesAsync(context, cancellationToken);
            var unknownTypes = GetUnknownRequestedFeatureTypes(publishedTypes, requestedTypes);
            if (unknownTypes.Length > 0)
            {
                if (await RequiresAuthenticationForWithheldTypesAsync(context, unknownTypes, cancellationToken)
                    .ConfigureAwait(false))
                {
                    AccessPolicyHelpers.AppendAuthenticationChallenge(context);
                    return Wfs20ErrorResults.CreateUnauthorized(
                        context,
                        "AccessDenied",
                        AccessPolicyHelpers.AuthRequiredMessage,
                        "typeNames");
                }

                var requestedTypeMessage = unknownTypes.Length == 1
                    ? $"Unknown feature type '{unknownTypes[0]}'."
                    : $"Unknown feature types: {string.Join(", ", unknownTypes.Select(type => $"'{type}'"))}.";
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "InvalidParameterValue",
                    requestedTypeMessage,
                    "typeNames");
            }

            var selectedTypes = await WithCallerMasksAsync(
                context, ResolveRequestedFeatureTypes(publishedTypes, requestedTypes), cancellationToken).ConfigureAwait(false);
            RecordWfsLayerUsage(context, Wfs20Utilities.Operations.GetPropertyValue, selectedTypes);
            if (selectedTypes.Length == 0)
            {
                return isHitsRequest
                    ? CreateHitsValueCollectionXmlResult(0)
                    : CreateEmptyValueCollectionResult(normalizedOutputFormat);
            }

            var wfsUrl = BaseUrlResolver.PreserveToken(context.Request, $"{BaseUrlResolver.GetBaseUrl(context)}/wfs");
            var planSet = await BuildLayerValuePlansAsync(
                selectedTypes,
                valueReference,
                sortBy,
                bbox,
                filter,
                resourceId,
                srsName,
                offset,
                maxFeatures,
                cancellationToken);

            var pagingLinks = isHitsRequest
                ? new PagingLinks(null, null)
                : BuildValueCollectionPagingLinks(
                    wfsUrl,
                    selectedTypes,
                    valueReference,
                    outputFormat,
                    sortBy,
                    bbox,
                    filter,
                    resourceId,
                    srsName,
                    offset,
                    maxFeatures,
                    planSet.TotalMatched);

            if (isHitsRequest)
            {
                Wfs20Log.GetPropertyValueReturned(_logger, 0);
                return CreateHitsValueCollectionXmlResult(planSet.TotalMatched);
            }

            if (planSet.TotalMatched == 0)
            {
                return CreateEmptyValueCollectionResult(normalizedOutputFormat, pagingLinks.Next, pagingLinks.Previous);
            }

            var (result, returnedCount) = string.Equals(normalizedOutputFormat, Wfs20Utilities.OutputFormats.Gml32, StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(normalizedOutputFormat, Wfs20Utilities.OutputFormats.Gml32Simplified, StringComparison.OrdinalIgnoreCase)
                ? await BuildValueCollectionResultAsync(planSet, pagingLinks.Next, pagingLinks.Previous, cancellationToken)
                : await BuildValueJsonResultAsync(planSet, normalizedOutputFormat, cancellationToken);
            Wfs20Log.GetPropertyValueReturned(_logger, returnedCount);
            return result;
        }
        catch (WfsQueryException ex)
        {
            Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                ex.ExceptionCode,
                ex.Message,
                ex.Locator);
        }
        catch (ResourceAccessDeniedException)
        {
            return CreateRefusedTypeResult(context);
        }
        catch (Exception ex) when (IsRequestValidationFailure(ex))
        {
            Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                DescribeValidationFailure(ex));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException &&
                                   (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            // Intentional catch-all: outermost GetPropertyValue request boundary.
            // Already logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20Log.DatabaseQueryFailed(_logger, ex, Wfs20Utilities.Operations.GetPropertyValue, ex.Message);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process GetPropertyValue request.");
        }
    }

    private async Task<LayerValuePlanSet> BuildLayerValuePlansAsync(
        IReadOnlyList<WfsFeatureTypeDescriptor> featureTypes,
        string valueReference,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? srsName,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        var plans = ImmutableArray.CreateBuilder<LayerValuePlan>(featureTypes.Count);
        var remainingOffset = offset;
        var remainingCount = count;
        long totalMatched = 0;

        foreach (var featureType in featureTypes)
        {
            var resolvedValueReference = ResolveValueReference(featureType, valueReference);
            var query = await BuildValueQueryAsync(
                featureType,
                resolvedValueReference,
                sortBy,
                bbox,
                filter,
                resourceId,
                srsName,
                enforceResourceIdTypeMatch: true,
                requireResourceIdQualifier: featureTypes.Count > 1,
                cancellationToken: cancellationToken);

            var reader = await ResolveQueryReaderAsync(featureType, cancellationToken).ConfigureAwait(false);
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(featureType.Publication);
            var layerMatched = await reader.CountAsync(featureType.StorageLayerId, query, cancellationToken)
                .ConfigureAwait(false);
            totalMatched += layerMatched;

            if (layerMatched == 0)
            {
                continue;
            }

            if (remainingOffset >= layerMatched)
            {
                remainingOffset -= (int)Math.Min(remainingOffset, layerMatched);
                continue;
            }

            if (remainingCount <= 0)
            {
                continue;
            }

            var layerOffset = remainingOffset;
            remainingOffset = 0;
            var availableCount = layerMatched - layerOffset;
            var layerLimit = (int)Math.Min(remainingCount, Math.Min(availableCount, int.MaxValue));

            if (layerLimit <= 0)
            {
                continue;
            }

            plans.Add(new LayerValuePlan(
                featureType,
                query with { Offset = layerOffset, Limit = layerLimit },
                layerMatched,
                resolvedValueReference,
                srsName,
                reader));

            remainingCount -= layerLimit;
        }

        return new LayerValuePlanSet(plans.ToImmutable(), totalMatched);
    }

    private async ValueTask<FeatureQuery> BuildValueQueryAsync(
        WfsFeatureTypeDescriptor descriptor,
        ValueReferenceResolution valueReference,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? srsName,
        bool enforceResourceIdTypeMatch,
        bool requireResourceIdQualifier,
        CancellationToken cancellationToken)
    {
        // A computed value is evaluated from the stored attributes, so its query reads all of them.
        ImmutableArray<string>? outFields = valueReference switch
        {
            { IsGeometry: true } or { IsFeatureId: true } => ImmutableArray<string>.Empty,
            { IsComputed: true } => null,
            _ => ImmutableArray.Create(valueReference.CanonicalName)
        };
        var fieldAliases = descriptor.Publication.FieldAliases;

        var (normalizedFilter, normalizedResourceId) = NormalizeFilterInputs(filter, resourceId);
        var sqlFilter = await TranslateFesFilterAsync(descriptor.Resource, new FesFilterInput(normalizedFilter) { FieldAliases = fieldAliases }, cancellationToken).ConfigureAwait(false);
        var orderBy = ParseSortBy(descriptor.Resource, sortBy, fieldAliases);
        var spatialFilter = await ParseBboxFilterForResourceAsync(new BboxQuery(bbox, descriptor.Resource, WfsVersion: null), cancellationToken).ConfigureAwait(false);
        await EnsureServableBboxCrsAsync(spatialFilter, descriptor.Resource, cancellationToken).ConfigureAwait(false);
        var resourceIds = ParseResourceIds(normalizedResourceId, descriptor, enforceResourceIdTypeMatch, requireResourceIdQualifier);
        sqlFilter = resourceIds.MatchesNothing
            ? SqlFragmentHelpers.CombineSqlFilters(sqlFilter, FalseSqlFilter)
            : sqlFilter;
        var outputSrid = await ResolveRequestedOutputSridAsync(descriptor.Resource, srsName, cancellationToken).ConfigureAwait(false);
        var outputAxisOrder = await ResolveOutputAxisOrderAsync(srsName, outputSrid, cancellationToken).ConfigureAwait(false);
        var queryAdapterResult = await _queryParameterAdapter.ConvertAsync(
            new Wfs20QueryRequest
            {
                SqlFilter = sqlFilter,
                ObjectIds = resourceIds.ObjectIds,
                OutFields = outFields,
                OrderBy = orderBy,
                SpatialFilter = spatialFilter,
                OutputCrs = QueryCrs.Create(outputSrid, outputAxisOrder)
            },
            cancellationToken).ConfigureAwait(false);
        if (!queryAdapterResult.IsSuccess || queryAdapterResult.Query == null)
        {
            throw new ArgumentException(queryAdapterResult.ErrorMessage ?? "Invalid WFS query parameters.");
        }

        var unifiedQuery = _queryProcessor.OptimizeQuery(queryAdapterResult.Query.Value, descriptor.Resource);
        var validation = _queryProcessor.ValidateQuery(unifiedQuery, descriptor.Resource);
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage ?? "Invalid WFS query parameters.");
        }

        return _queryProcessor.ToFeatureQuery(unifiedQuery, descriptor.Resource);
    }

    private async Task<(IResult Result, int ReturnedCount)> BuildValueCollectionResultAsync(
        LayerValuePlanSet planSet,
        string? next,
        string? previous,
        CancellationToken cancellationToken)
    {
        var queryResults = new List<(LayerValuePlan Plan, ImmutableArray<GmlFeature>? GmlFeatures, ImmutableArray<Feature>? Features)>(planSet.Plans.Length);
        var returnedCount = 0;

        foreach (var plan in planSet.Plans)
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(plan.Descriptor.Publication);
            if (plan.ValueReference.IsGeometry)
            {
                var gmlFeatures = await QueryValueGmlFeaturesAsync(plan, cancellationToken).ConfigureAwait(false);
                queryResults.Add((plan, gmlFeatures, null));
                returnedCount += gmlFeatures.Length;
                continue;
            }

            var features = await ReaderFor(plan).QueryAsync(plan.Descriptor.StorageLayerId, plan.Query, cancellationToken);
            queryResults.Add((plan, null, features.Items));
            returnedCount += features.Items.Length;
        }

        var xml = WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "ValueCollection", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("xmlns", "gml", null, Wfs20Utilities.GmlNamespace);
            writer.WriteAttributeString("timeStamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberMatched", planSet.TotalMatched.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberReturned", returnedCount.ToString(CultureInfo.InvariantCulture));
            WritePagingAttributes(writer, next, previous);

            foreach (var queryResult in queryResults)
            {
                if (queryResult.Plan.ValueReference.IsGeometry)
                {
                    foreach (var feature in queryResult.GmlFeatures ?? ImmutableArray<GmlFeature>.Empty)
                    {
                        writer.WriteStartElement("wfs", "member", Wfs20Utilities.WfsNamespace);
                        if (!string.IsNullOrWhiteSpace(feature.GeometryGml))
                        {
                            var valuePlan = queryResult.Plan;
                            writer.WriteRaw(GeometryMarkup(
                                RelabelCrs84SrsName(feature.GeometryGml, valuePlan.Query, valuePlan.RequestedSrsName),
                                BuildFeatureId(valuePlan.Descriptor, feature.Id)));
                        }
                        writer.WriteEndElement();
                    }

                    continue;
                }

                foreach (var feature in queryResult.Features ?? ImmutableArray<Feature>.Empty)
                {
                    writer.WriteStartElement("wfs", "member", Wfs20Utilities.WfsNamespace);
                    var value = ExtractValue(feature, queryResult.Plan.ValueReference);
                    if (value is not null)
                    {
                        writer.WriteString(ConvertValueReferenceToInvariantString(value, queryResult.Plan.ValueReference));
                    }
                    writer.WriteEndElement();
                }
            }
            writer.WriteEndElement();
            writer.WriteEndDocument();
        });

        return (Results.Content(xml, MediaTypes.Gml, Encoding.UTF8), returnedCount);
    }

    private async Task<(IResult Result, int ReturnedCount)> BuildValueJsonResultAsync(
        LayerValuePlanSet planSet,
        string normalizedFormat,
        CancellationToken cancellationToken)
    {
        var features = new List<GeoJsonFeature>();

        foreach (var plan in planSet.Plans)
        {
            // GeoJSON positions are always longitude,latitude (RFC 7946 §3.1.1);
            // OutputAxisOrder applies only to GML serialization.
            const AxisOrder axisOrder = AxisOrder.EastNorth;
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(plan.Descriptor.Publication);
            var featureResult = await ReaderFor(plan).QueryAsync(plan.Descriptor.StorageLayerId, plan.Query, cancellationToken);
            foreach (var feature in featureResult.Items)
            {
                var featureId = BuildFeatureId(plan.Descriptor, feature.Id);
                var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                SimpleGeoJsonGeometry? geometry = null;

                if (plan.ValueReference.IsGeometry)
                {
                    geometry = feature.Geometry is null
                        ? null
                        : _geometryServices.ConvertWkbToSimpleGeometry(feature.Geometry, axisOrder);
                }
                else if (plan.ValueReference.IsFeatureId)
                {
                    properties["id"] = featureId;
                }
                else
                {
                    properties[plan.ValueReference.ExposedName] = ExtractValue(feature, plan.ValueReference);
                }

                features.Add(OgcGeoJsonFeatureBuilder.Create(featureId, properties, geometry));
            }
        }

        var payload = OgcGeoJsonFeatureBuilder.CreateCollection(features, planSet.TotalMatched);

        var contentType = string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase)
            ? MediaTypes.Json
            : MediaTypes.GeoJson;

        return (Results.Json(payload, OgcClassicJsonContext.Default.FeatureCollection, contentType: contentType), features.Count);
    }

    private static ValueReferenceResolution ResolveValueReference(WfsFeatureTypeDescriptor descriptor, string valueReference)
    {
        var resource = descriptor.Resource;
        var fieldAliases = descriptor.Publication.FieldAliases;
        var resolvedName = WfsPropertyNameResolver.Resolve(
            new WfsPropertyNameRequest(resource, valueReference) { AllowGeometryAlias = true, FieldAliases = fieldAliases })
            ?? throw new ArgumentException($"Unknown valueReference '{valueReference}' for feature type '{resource.Metadata.Name}'.");

        var geometryField = resource.FindPrimaryGeometryField();
        var primaryKeyField = resource.FindPrimaryIdField();
        var isGeometry = geometryField is not null &&
                         geometryField.Name.Equals(resolvedName, StringComparison.OrdinalIgnoreCase);
        var field = resource.SchemaFields.FirstOrDefault(candidate =>
            candidate.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography) &&
            candidate.Name.Equals(resolvedName, StringComparison.OrdinalIgnoreCase));
        var isFeatureId = (primaryKeyField is not null &&
                           primaryKeyField.Name.Equals(resolvedName, StringComparison.OrdinalIgnoreCase)) ||
                          (field is null && resolvedName.Equals("objectid", StringComparison.OrdinalIgnoreCase));

        return new ValueReferenceResolution(valueReference, resolvedName, isGeometry, isFeatureId, field)
        {
            ExposedFields = OgcExposedFieldMapping.For(resource, fieldAliases)
        };
    }

    private static object? ExtractValue(Feature feature, ValueReferenceResolution valueReference)
    {
        if (valueReference.IsFeatureId)
        {
            return feature.Id;
        }

        if (valueReference is { IsComputed: true, Field: { } computedField })
        {
            return valueReference.ExposedFields.EvaluateComputed(computedField, feature.Attributes);
        }

        return feature.Attributes.TryGetValue(valueReference.CanonicalName, out var value)
            ? value
            : null;
    }

    private static string ConvertValueReferenceToInvariantString(object? value, ValueReferenceResolution valueReference)
        => valueReference.Field is { } field
            ? ConvertFieldValueToInvariantString(value, field) ?? string.Empty
            : ConvertToInvariantString(value);

    private static bool IsSupportedValueOutputFormat(string format)
    {
        return string.Equals(format, Wfs20Utilities.OutputFormats.Gml32, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, Wfs20Utilities.OutputFormats.Gml32Simplified, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, Wfs20Utilities.OutputFormats.GeoJson, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase);
    }

    private static IResult CreateEmptyValueCollectionResult(
        string normalizedFormat,
        string? next = null,
        string? previous = null)
    {
        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.GeoJson, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase))
        {
            var payload = OgcGeoJsonFeatureBuilder.CreateCollection(Array.Empty<GeoJsonFeature>(), 0);

            var contentType = string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase)
                ? MediaTypes.Json
                : MediaTypes.GeoJson;

            return Results.Json(payload, OgcClassicJsonContext.Default.FeatureCollection, contentType: contentType);
        }

        return CreateEmptyValueCollectionXmlResult(next, previous);
    }

    private static IResult CreateEmptyValueCollectionXmlResult(
        string? next = null,
        string? previous = null)
        => CreateHitsValueCollectionXmlResult(0, next, previous);

    private static IResult CreateHitsValueCollectionXmlResult(
        long totalMatched,
        string? next = null,
        string? previous = null)
    {
        var xml = WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "ValueCollection", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("xmlns", "gml", null, Wfs20Utilities.GmlNamespace);
            writer.WriteAttributeString("timeStamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberMatched", totalMatched.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberReturned", "0");
            WritePagingAttributes(writer, next, previous);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        });

        return Results.Content(xml, MediaTypes.Gml, Encoding.UTF8);
    }

    private static PagingLinks BuildValueCollectionPagingLinks(
        string wfsUrl,
        IReadOnlyList<WfsFeatureTypeDescriptor> selectedTypes,
        string valueReference,
        string? outputFormat,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? srsName,
        int offset,
        int pageSize,
        long totalMatched)
    {
        if (pageSize <= 0 || selectedTypes.Count == 0)
        {
            return new PagingLinks(null, null);
        }

        var nextOffset = (long)offset + pageSize;
        var next = nextOffset < totalMatched && nextOffset <= int.MaxValue
            ? BuildGetPropertyValuePagingLink(
                wfsUrl,
                selectedTypes,
                valueReference,
                outputFormat,
                sortBy,
                bbox,
                filter,
                resourceId,
                srsName,
                (int)nextOffset,
                pageSize)
            : null;
        var previous = offset > 0
            ? BuildGetPropertyValuePagingLink(
                wfsUrl,
                selectedTypes,
                valueReference,
                outputFormat,
                sortBy,
                bbox,
                filter,
                resourceId,
                srsName,
                Math.Max(offset - pageSize, 0),
                pageSize)
            : null;

        return new PagingLinks(next, previous);
    }

    private static string BuildGetPropertyValuePagingLink(
        string wfsUrl,
        IReadOnlyList<WfsFeatureTypeDescriptor> selectedTypes,
        string valueReference,
        string? outputFormat,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? srsName,
        int offset,
        int count)
    {
        var typeNames = selectedTypes.Select(descriptor => descriptor.QualifiedName).ToArray();
        var queryParts = new List<string>
        {
            $"SERVICE={Uri.EscapeDataString(Wfs20Utilities.ServiceType)}",
            $"VERSION={Uri.EscapeDataString(Wfs20Utilities.Version)}",
            $"REQUEST={Uri.EscapeDataString(Wfs20Utilities.Operations.GetPropertyValue)}",
            $"TYPENAMES={Uri.EscapeDataString(string.Join(',', typeNames))}",
            $"VALUEREFERENCE={Uri.EscapeDataString(valueReference)}",
            $"COUNT={count.ToString(CultureInfo.InvariantCulture)}",
            $"STARTINDEX={offset.ToString(CultureInfo.InvariantCulture)}"
        };

        AppendQueryPart(queryParts, "OUTPUTFORMAT", outputFormat);
        AppendQueryPart(queryParts, "SORTBY", sortBy);
        AppendQueryPart(queryParts, "BBOX", bbox);
        AppendQueryPart(queryParts, "FILTER", filter);
        AppendQueryPart(queryParts, "RESOURCEID", resourceId);
        AppendQueryPart(queryParts, "SRSNAME", srsName);

        return AppendWfsQueryString(wfsUrl, string.Join("&", queryParts));
    }

    private sealed record LayerValuePlan(
        WfsFeatureTypeDescriptor Descriptor,
        FeatureQuery Query,
        long MatchedCount,
        ValueReferenceResolution ValueReference,
        string? RequestedSrsName = null,
        IFeatureReader? Reader = null);

    private IFeatureReader ReaderFor(LayerValuePlan plan) => plan.Reader ?? _featureReader;

    private Task<ImmutableArray<GmlFeature>> QueryValueGmlFeaturesAsync(
        LayerValuePlan plan,
        CancellationToken cancellationToken)
        => QueryGmlFeaturesAsync(
            new LayerQueryPlan(plan.Descriptor, plan.Query, plan.MatchedCount, plan.RequestedSrsName, plan.Reader),
            cancellationToken);

    private readonly record struct LayerValuePlanSet(
        ImmutableArray<LayerValuePlan> Plans,
        long TotalMatched);

    private readonly record struct ValueReferenceResolution(
        string RequestedName,
        string CanonicalName,
        bool IsGeometry,
        bool IsFeatureId,
        MetadataV2Field? Field)
    {
        public required OgcExposedFieldMapping ExposedFields { get; init; }
        public bool IsComputed => Field is not null && OgcExposedFieldMapping.IsComputed(Field);
        public string ExposedName => Field is null ? CanonicalName : ExposedFields.ExposedNameOf(Field);
    }
}

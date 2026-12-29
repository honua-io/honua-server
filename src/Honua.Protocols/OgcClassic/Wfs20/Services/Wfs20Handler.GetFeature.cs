// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.ServiceDefaults;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    public async Task<IResult> HandleGetFeatureAsync(
        HttpContext context,
        string? typeNames,
        string? outputFormat,
        string? count,
        string? startIndex,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? propertyName,
        string? srsName,
        string? resultType,
        CancellationToken cancellationToken = default)
    {
        using var cqlScope = WfsCqlFilterHelper.BeginScope(WfsCqlFilterHelper.GetRequestCqlFilter(context));
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "wfs20.get_feature", ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Wfs20);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.GetFeature);
        activity?.SetTag("wfs.type_names", typeNames ?? "ALL");
        activity?.SetTag("wfs.output_format", outputFormat ?? Wfs20Utilities.OutputFormats.Default);

        var normalizedFormat = Wfs20Utilities.OutputFormats.NormalizeOutputFormat(outputFormat);
        if (!Wfs20Utilities.TryNormalizeResultType(resultType, out var normalizedResultType))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Invalid RESULTTYPE parameter '{resultType}'. Supported values are 'results' and 'hits'.",
                "resultType");
        }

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

        var requestedTypes = Wfs20Utilities.ParseTypeNames(typeNames);
        if (requestedTypes.Length == 0 && string.IsNullOrWhiteSpace(resourceId))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "GetFeature requires a typeNames or resourceId parameter.",
                "typeNames");
        }

        var isHitsRequest = string.Equals(normalizedResultType, "hits", StringComparison.OrdinalIgnoreCase);

        Wfs20Log.GetFeatureRequested(_logger, typeNames ?? "ALL", normalizedFormat);

        try
        {
            if (!IsSupportedFeatureOutputFormat(normalizedFormat))
            {
                Wfs20Log.UnsupportedOutputFormatRequested(_logger, outputFormat ?? normalizedFormat);
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "InvalidParameterValue",
                    $"Unsupported output format '{outputFormat}'. Supported formats: {string.Join(", ", Wfs20Utilities.OutputFormats.All)}",
                    "outputFormat");
            }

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

            var hasXmlQueries = TryGetMultiQueryXmlRequest(context, out var xmlQueries);
            if (hasXmlQueries || TryParseMultiQueryKvp(requestedTypes, propertyName, filter, sortBy, srsName, out xmlQueries))
            {
                if (hasXmlQueries)
                {
                    WfsCqlFilterHelper.EnsureSingleExpressionForXmlQueries(WfsCqlFilterHelper.Current);
                }

                var multiQuery = new MultiQueryRequest(publishedTypes, xmlQueries, normalizedFormat)
                {
                    OutputFormat = outputFormat,
                    MaxFeatures = maxFeatures,
                    Offset = offset,
                    SortBy = sortBy,
                    Bbox = bbox,
                    ResourceId = resourceId,
                    FallbackSrsName = srsName,
                    NormalizedResultType = normalizedResultType,
                    IsHitsRequest = isHitsRequest
                };
                return await HandleGetFeatureXmlQueriesAsync(context, multiQuery, cancellationToken);
            }

            var requested = SelectRequestedFeatureTypes(
                publishedTypes, requestedTypes, ResourceIdSelectingTypes(resourceId, filter));
            var page = new LayerPage(offset, maxFeatures, isHitsRequest ? null : normalizedFormat);
            var canPage = CanAttemptPagedGetFeatureFastPath(requested, isHitsRequest, maxFeatures);
            var registration = canPage || CanReadExactFirstPage(requested.Length, page)
                ? await TryPrepareRegisteredQueryAsync(context, requested[0], cancellationToken).ConfigureAwait(false)
                : null;
            var selectedTypes = registration is null
                ? await WithCallerMasksAsync(context, requested, cancellationToken).ConfigureAwait(false)
                : ImmutableArray.Create(WithVisibleResource(requested[0], registration.CallerResource));
            RecordWfsLayerUsage(context, Wfs20Utilities.Operations.GetFeature, selectedTypes);
            var wfsUrl = $"{BaseUrlResolver.GetBaseUrl(context)}/wfs";
            if (selectedTypes.Length == 0)
            {
                return isHitsRequest
                    ? CreateHitsFeatureCollectionResult(0)
                    : MapBinaryFormat(normalizedFormat) is not null
                        ? throw BinaryFormatRequiresSingleType(normalizedFormat)
                        : CreateEmptyFeatureCollectionResult(normalizedFormat);
            }

            IFeatureReader? resolvedReader = null;
            if (canPage)
            {
                var descriptor = selectedTypes[0];
                // The publication may be bound to a provider that does not page, even when
                // the injected reader does. Decide from the reader this request will use.
                resolvedReader = await ResolveQueryReaderAsync(descriptor, cancellationToken, registration).ConfigureAwait(false);
                if (ReaderSupportsPagedGetFeatureFastPath(resolvedReader, normalizedFormat))
                {
                    using var singleCqlScope = WfsCqlFilterHelper.BeginScope(
                        WfsCqlFilterHelper.ResolveSingleTypeFilter(WfsCqlFilterHelper.Current, filter));
                    var builtQuery = await BuildFeatureQueryWithProjectionAsync(
                        new WfsFeatureQueryRequest
                        {
                            Descriptor = descriptor,
                            PropertyName = propertyName,
                            SortBy = sortBy,
                            Bbox = bbox,
                            Filter = filter,
                            ResourceId = resourceId,
                            SrsName = srsName,
                            ResourceIdMode = selectedTypes.Length > 1
                                ? ResourceIdMatchingMode.MultiTypeQualified
                                : ResourceIdMatchingMode.SingleType
                        },
                        cancellationToken).ConfigureAwait(false);
                    var query = builtQuery.Query with
                    {
                        Offset = offset,
                        Limit = maxFeatures
                    };

                    var pagingRequest = new WfsPagingRequest
                    {
                        WfsUrl = wfsUrl,
                        SelectedTypes = selectedTypes,
                        OutputFormat = outputFormat,
                        SortBy = sortBy,
                        Bbox = bbox,
                        Filter = filter,
                        ResourceId = resourceId,
                        PropertyName = propertyName,
                        SrsName = srsName,
                        ResultType = normalizedResultType,
                        Offset = offset,
                        PageSize = maxFeatures,
                        TotalMatched = 0
                    };
                    var pagedResult = await BuildPagedGetFeatureResultAsync(
                        new PagedGetFeatureInput
                        {
                            Descriptor = descriptor,
                            Query = query,
                            NormalizedFormat = normalizedFormat,
                            Reader = resolvedReader,
                            PagingRequest = pagingRequest,
                            RequestedOutFields = builtQuery.RequestedOutFields
                        },
                        cancellationToken);

                    Wfs20Log.GetFeatureReturned(
                        _logger,
                        pagedResult.ReturnedCount,
                        pagedResult.NumberMatchedSummary);

                    TryApplyPagedSingleFeatureETag(context, new PagedETagTarget(descriptor.Resource, builtQuery.RequestedQuery), pagedResult);
                    return pagedResult.Result;
                }
            }

            var planSet = await BuildLayerQueryPlansAsync(
                selectedTypes,
                new LayerQueryRequest(page)
                {
                    Registration = registration,
                    ResolvedReader = resolvedReader,
                    PropertyName = propertyName,
                    SortBy = sortBy,
                    Bbox = bbox,
                    Filter = filter,
                    ResourceId = resourceId,
                    SrsName = srsName
                },
                cancellationToken);

            if (planSet.TotalMatched == 0)
            {
                var emptyMetadata = BuildFeatureCollectionResponseMetadata(
                    wfsUrl,
                    selectedTypes,
                    outputFormat,
                    count,
                    sortBy,
                    bbox,
                    filter,
                    resourceId,
                    propertyName,
                    srsName,
                    normalizedResultType,
                    offset,
                    maxFeatures,
                    0,
                    0);
                return isHitsRequest
                    ? CreateHitsFeatureCollectionResult(0, emptyMetadata.SchemaLocation)
                    : await CreateEmptyCollectionOrBinaryAsync(
                        context,
                        (normalizedFormat, selectedTypes, emptyMetadata, planSet.CsvColumns),
                        cancellationToken);
            }

            if (isHitsRequest)
            {
                var hitsMetadata = BuildFeatureCollectionResponseMetadata(
                    wfsUrl,
                    selectedTypes,
                    outputFormat,
                    count,
                    sortBy,
                    bbox,
                    filter,
                    resourceId,
                    propertyName,
                    srsName,
                    normalizedResultType,
                    offset,
                    maxFeatures,
                    planSet.TotalMatched,
                    0);
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    var matchedSummary = planSet.TotalMatched.ToString(CultureInfo.InvariantCulture);
                    Wfs20Log.GetFeatureReturned(_logger, 0, matchedSummary);
                }
                return CreateHitsFeatureCollectionResult(
                    planSet.TotalMatched,
                    hitsMetadata.SchemaLocation,
                    hitsMetadata.PagingLinks.Next);
            }

            var expectedReturnedCount = planSet.Plans.Sum(plan => plan.Query.Limit ?? 0);
            var responseMetadata = BuildFeatureCollectionResponseMetadata(
                wfsUrl,
                selectedTypes,
                outputFormat,
                count,
                sortBy,
                bbox,
                filter,
                resourceId,
                propertyName,
                srsName,
                normalizedResultType,
                offset,
                maxFeatures,
                planSet.TotalMatched,
                expectedReturnedCount);

            return await FormatPlanSetResultAsync(planSet, CreatePlanOptions(context, (normalizedFormat, responseMetadata, selectedTypes, sortBy)), cancellationToken);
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
            var exceptionCode = ex.Message.Contains("boundedBy", StringComparison.OrdinalIgnoreCase)
                ? "OperationProcessingFailed"
                : "InvalidParameterValue";
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                exceptionCode,
                DescribeValidationFailure(ex));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException &&
                                   (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            // Intentional catch-all: outermost GetFeature request boundary. Already
            // logged (with exception) and mapped to a WFS ExceptionReport.
            Wfs20Log.DatabaseQueryFailed(_logger, ex, Wfs20Utilities.Operations.GetFeature, ex.Message);
            return StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process GetFeature request.");
        }
    }

    private readonly record struct MultiQueryRequest(
        ImmutableArray<WfsFeatureTypeDescriptor> PublishedTypes,
        IReadOnlyList<Wfs20XmlQueryParameters> Queries,
        string NormalizedFormat)
    {
        public string? OutputFormat { get; init; }
        public required int MaxFeatures { get; init; }
        public required int Offset { get; init; }
        public string? SortBy { get; init; }
        public string? Bbox { get; init; }
        public string? ResourceId { get; init; }
        public string? FallbackSrsName { get; init; }
        public string? NormalizedResultType { get; init; }
        public required bool IsHitsRequest { get; init; }
    }

    private async Task<IResult> HandleGetFeatureXmlQueriesAsync(
        HttpContext context,
        MultiQueryRequest request,
        CancellationToken cancellationToken)
    {
        var publishedTypes = request.PublishedTypes;
        var xmlQueries = request.Queries;
        if (ValidateQueryCount(context, xmlQueries, publishedTypes) is { } queryCountError)
        {
            return queryCountError;
        }

        var unknownTypes = xmlQueries
            .SelectMany(query => Wfs20Utilities.ParseTypeNames(query.TypeNames))
            .Where(requestedType => GetUnknownRequestedFeatureTypes(publishedTypes, new[] { requestedType }).Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (unknownTypes.Length > 0)
        {
            var requestedTypeMessage = unknownTypes.Length == 1
                ? $"Unknown feature type '{unknownTypes[0]}'."
                : $"Unknown feature types: {string.Join(", ", unknownTypes.Select(type => $"'{type}'"))}.";
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                requestedTypeMessage,
                "typeNames");
        }

        // Only the requested types are masked; published order is kept, because it orders the features and their paging.
        var requestedXmlTypes = xmlQueries.SelectMany(query => Wfs20Utilities.ParseTypeNames(query.TypeNames)).ToArray();
        var requestedPublicationIds = ResolveRequestedFeatureTypes(publishedTypes, requestedXmlTypes)
            .Select(static featureType => featureType.Publication.Metadata.Id)
            .ToHashSet(StringComparer.Ordinal);
        publishedTypes = await WithCallerMasksAsync(
            context,
            [.. publishedTypes.Where(featureType => requestedPublicationIds.Contains(featureType.Publication.Metadata.Id))],
            cancellationToken).ConfigureAwait(false);
        var planSet = await BuildXmlQueryPlansAsync(
            publishedTypes,
            xmlQueries,
            request.SortBy,
            request.Bbox,
            request.ResourceId,
            request.FallbackSrsName,
            request.Offset,
            request.MaxFeatures,
            cancellationToken);

        var selectedTypes = xmlQueries
            .SelectMany(query => ResolveRequestedFeatureTypes(publishedTypes, Wfs20Utilities.ParseTypeNames(query.TypeNames)))
            .DistinctBy(static descriptor => descriptor.QualifiedName, StringComparer.Ordinal)
            .ToArray();
        RecordWfsLayerUsage(context, Wfs20Utilities.Operations.GetFeature, selectedTypes);
        var wfsUrl = $"{BaseUrlResolver.GetBaseUrl(context)}/wfs";

        // Collect per-query FILTER and PROPERTYNAME values as semicolon-delimited strings,
        // matching the KVP multi-query encoding (WFS 2.0 §8.8.6.5).  Paging links built
        // from these values correctly re-apply the original filter predicates on page 2+.
        var xmlQueryFilter = xmlQueries.Any(q => !string.IsNullOrEmpty(q.Filter))
            ? string.Join(";", xmlQueries.Select(q => q.Filter ?? string.Empty))
            : null;
        var xmlQueryPropertyName = xmlQueries.Any(q => !string.IsNullOrEmpty(q.PropertyName))
            ? string.Join(";", xmlQueries.Select(q => q.PropertyName ?? string.Empty))
            : null;
        var pagingTypeNames = xmlQueries
            .SelectMany(query => Wfs20Utilities.ParseTypeNames(query.TypeNames))
            .ToArray();

        if (planSet.TotalMatched == 0)
        {
            var emptyMetadata = BuildFeatureCollectionResponseMetadata(
                wfsUrl,
                selectedTypes,
                request.OutputFormat,
                request.MaxFeatures.ToString(CultureInfo.InvariantCulture),
                request.SortBy,
                request.Bbox,
                xmlQueryFilter,
                request.ResourceId,
                xmlQueryPropertyName,
                request.FallbackSrsName,
                request.NormalizedResultType,
                request.Offset,
                request.MaxFeatures,
                0,
                0,
                pagingTypeNames);
            return request.IsHitsRequest
                ? CreateHitsFeatureCollectionResult(0, emptyMetadata.SchemaLocation)
                : await CreateEmptyCollectionOrBinaryAsync(
                    context,
                    (request.NormalizedFormat, [.. selectedTypes], emptyMetadata, planSet.CsvColumns),
                    cancellationToken);
        }

        var responseMetadata = BuildFeatureCollectionResponseMetadata(
            wfsUrl,
            selectedTypes,
            request.OutputFormat,
            request.MaxFeatures.ToString(CultureInfo.InvariantCulture),
            request.SortBy,
            request.Bbox,
            xmlQueryFilter,
            request.ResourceId,
            xmlQueryPropertyName,
            request.FallbackSrsName,
            request.NormalizedResultType,
            request.Offset,
            request.MaxFeatures,
            planSet.TotalMatched,
            request.IsHitsRequest ? 0 : planSet.Plans.Sum(plan => plan.Query.Limit ?? 0),
            pagingTypeNames);

        if (request.IsHitsRequest)
        {
            return CreateHitsFeatureCollectionResult(
                planSet.TotalMatched,
                responseMetadata.SchemaLocation,
                responseMetadata.PagingLinks.Next);
        }

        return await FormatPlanSetResultAsync(planSet, CreatePlanOptions(context, (request.NormalizedFormat, responseMetadata, [.. selectedTypes], request.SortBy)), cancellationToken);
    }

    private sealed class PlanFormatOptions
    {
        public required string NormalizedFormat { get; init; }
        public required FeatureCollectionResponseMetadata ResponseMetadata { get; init; }
        public required HttpContext Context { get; init; }
        public required ImmutableArray<WfsFeatureTypeDescriptor> SelectedTypes { get; init; }
        public FeatureBinaryExportOrder Ordering { get; init; } = FeatureBinaryExportOrder.SpatialIndex;
    }

    private static PlanFormatOptions CreatePlanOptions(
        HttpContext context,
        (string NormalizedFormat, FeatureCollectionResponseMetadata ResponseMetadata, ImmutableArray<WfsFeatureTypeDescriptor> SelectedTypes, string? SortBy) args)
        => new()
        {
            NormalizedFormat = args.NormalizedFormat,
            ResponseMetadata = args.ResponseMetadata,
            Context = context,
            SelectedTypes = args.SelectedTypes,
            Ordering = ResolveBinaryExportOrder(args.SortBy)
        };

    private async Task<IResult> CreateEmptyCollectionOrBinaryAsync(
        HttpContext context,
        (string NormalizedFormat, ImmutableArray<WfsFeatureTypeDescriptor> SelectedTypes, FeatureCollectionResponseMetadata Metadata, WfsCsvColumns? CsvColumns) args,
        CancellationToken cancellationToken)
        => MapBinaryFormat(args.NormalizedFormat) is not null
            ? await BuildEmptyBinaryExportResultAsync(
                new EmptyBinaryExportInput
                {
                    Context = context,
                    NormalizedFormat = args.NormalizedFormat,
                    SelectedTypes = args.SelectedTypes
                },
                cancellationToken)
            : CreateEmptyFeatureCollectionResult(args.NormalizedFormat, args.Metadata, args.CsvColumns);

    private static FeatureBinaryExportOrder ResolveBinaryExportOrder(string? sortBy)
        => string.IsNullOrWhiteSpace(sortBy)
            ? FeatureBinaryExportOrder.SpatialIndex
            : FeatureBinaryExportOrder.PreserveInput;

    private async Task<IResult> FormatPlanSetResultAsync(
        LayerQueryPlanSet planSet,
        PlanFormatOptions options,
        CancellationToken cancellationToken)
    {
        var formatted = await BuildFormattedPlanResultAsync(planSet, options, cancellationToken);

        if (formatted.ReturnedCount == 1 &&
            planSet.Plans.Length == 1 &&
            planSet.TotalMatched == 1 &&
            formatted.SingleFeature is { } singleFeature)
        {
            var plan = planSet.Plans[0];
            TrySetSingleFeatureETag(
                options.Context,
                new SingleFeatureETagSource(plan.Descriptor.Resource, plan.RequestedQuery, singleFeature));
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            var matchedSummary = planSet.TotalMatched.ToString(CultureInfo.InvariantCulture);
            Wfs20Log.GetFeatureReturned(_logger, formatted.ReturnedCount, matchedSummary);
        }

        return formatted.Result;
    }

    private async Task<FormattedPlanResult> BuildFormattedPlanResultAsync(
        LayerQueryPlanSet planSet,
        PlanFormatOptions options,
        CancellationToken cancellationToken)
        => options.NormalizedFormat switch
        {
            Wfs20Utilities.OutputFormats.Csv => await BuildCsvResultAsync(planSet, cancellationToken),
            Wfs20Utilities.OutputFormats.Shapefile
                or Wfs20Utilities.OutputFormats.GeoPackage
                or Wfs20Utilities.OutputFormats.FlatGeobuf => await BuildBinaryExportResultAsync(planSet, options, cancellationToken),
            Wfs20Utilities.OutputFormats.GeoJson or Wfs20Utilities.OutputFormats.Json => await BuildJsonResultAsync(
                planSet,
                new JsonResultFormat(options.NormalizedFormat, options.ResponseMetadata.PagingLinks),
                cancellationToken),
            _ => await BuildGmlResultAsync(
                planSet,
                options.ResponseMetadata.SchemaLocation,
                options.ResponseMetadata.PagingLinks.Next,
                options.ResponseMetadata.PagingLinks.Previous,
                cancellationToken)
        };

    // Each query reads every feature type it resolves to (a query without type names resolves to all
    // of them), so the resolved total is bounded like map layers.
    private static IResult? ValidateQueryCount(
        HttpContext context,
        IReadOnlyList<Wfs20XmlQueryParameters> xmlQueries,
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes)
    {
        var requested = xmlQueries.Sum(query =>
            ResolveRequestedFeatureTypes(publishedTypes, Wfs20Utilities.ParseTypeNames(query.TypeNames)).Length);
        var maxQueries = MapLayerRequestLimit.ResolveForService(context.RequestServices, publishedTypes.Length);
        return requested <= maxQueries
            ? null
            : Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"GetFeature may name at most {maxQueries.ToString(CultureInfo.InvariantCulture)} queries or feature types.",
                "typeNames");
    }

    private async Task<LayerQueryPlanSet> BuildXmlQueryPlansAsync(
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes,
        IReadOnlyList<Wfs20XmlQueryParameters> xmlQueries,
        string? sortBy,
        string? bbox,
        string? resourceId,
        string? fallbackSrsName,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        var firstFesFilter = xmlQueries.FirstOrDefault(q => !string.IsNullOrWhiteSpace(q.Filter))?.Filter;
        var perQueryCqlFilters = WfsCqlFilterHelper.ResolvePerTypeFilters(
            WfsCqlFilterHelper.Current, firstFesFilter, xmlQueries.Count);
        var budget = new PagingBudget { RemainingOffset = offset, RemainingCount = count };
        var csvProjections = new List<WfsCsvProjection>();
        long totalMatched = 0;

        for (var queryIndex = 0; queryIndex < xmlQueries.Count; queryIndex++)
        {
            var xmlQuery = xmlQueries[queryIndex];
            using var queryCqlScope = WfsCqlFilterHelper.BeginScope(perQueryCqlFilters?[queryIndex]);
            var selectedTypes = ResolveRequestedFeatureTypes(
                publishedTypes,
                Wfs20Utilities.ParseTypeNames(xmlQuery.TypeNames));
            foreach (var featureType in selectedTypes)
            {
                var builtQuery = await BuildFeatureQueryWithProjectionAsync(
                    new WfsFeatureQueryRequest
                    {
                        Descriptor = featureType,
                        PropertyName = xmlQuery.PropertyName,
                        SortBy = xmlQuery.SortBy ?? sortBy,
                        Bbox = bbox,
                        Filter = xmlQuery.Filter,
                        ResourceId = resourceId,
                        SrsName = xmlQuery.SrsName ?? fallbackSrsName,
                        ResourceIdMode = selectedTypes.Length > 1
                            ? ResourceIdMatchingMode.MultiTypeQualified
                            : ResourceIdMatchingMode.SingleType
                    },
                    cancellationToken).ConfigureAwait(false);

                var reader = await ResolveQueryReaderAsync(featureType, cancellationToken).ConfigureAwait(false);
                using var definitionFilterScope = LayerDefinitionFilterScope.Push(featureType.Publication);
                var layerMatched = await reader.CountAsync(featureType.StorageLayerId, builtQuery.Query, cancellationToken)
                    .ConfigureAwait(false);
                totalMatched += layerMatched;
                csvProjections.Add(new WfsCsvProjection(featureType, builtQuery.RequestedOutFields ?? builtQuery.Query.OutFields));

                TryAddPagingPlan(budget, new PagingPlanCandidate
                {
                    FeatureType = featureType,
                    BuiltQuery = builtQuery,
                    LayerMatched = layerMatched,
                    Reader = reader,
                    SrsName = xmlQuery.SrsName ?? fallbackSrsName,
                    PropertyName = xmlQuery.PropertyName
                });
            }
        }

        return new LayerQueryPlanSet(budget.Plans.ToImmutableArray(), totalMatched)
        {
            CsvColumns = BuildCsvColumns(csvProjections)
        };
    }

    private static bool TryGetMultiQueryXmlRequest(
        HttpContext context,
        out Wfs20XmlQueryParameters[] queries)
    {
        if (context.Items.TryGetValue(Wfs20DispatcherEndpoint.ParsedXmlQueriesItemKey, out var value) &&
            value is Wfs20XmlQueryParameters[] parsedQueries &&
            parsedQueries.Length > 1)
        {
            queries = parsedQueries;
            return true;
        }

        queries = [];
        return false;
    }

    private static bool TryParseMultiQueryKvp(
        string[] typeNameTokens,
        string? propertyName,
        string? filter,
        string? sortBy,
        string? srsName,
        out Wfs20XmlQueryParameters[] queries)
    {
        queries = [];
        if (typeNameTokens.Length < 2)
        {
            return false;
        }

        var propertyTokens = SplitKvpMultiValue(propertyName);
        var filterTokens = SplitKvpMultiValue(filter);
        if ((propertyTokens.Length > 1 && propertyTokens.Length != typeNameTokens.Length) ||
            (filterTokens.Length > 1 && filterTokens.Length != typeNameTokens.Length))
        {
            return false;
        }

        // A normal KVP request may name multiple types with one shared filter. Only treat the
        // request as a multi-query continuation when a per-query value is present. This is the
        // shape emitted by the XML multi-Query paging link.
        if (propertyTokens.Length < 2 && filterTokens.Length < 2)
        {
            return false;
        }

        queries = typeNameTokens
            .Select((typeName, index) => new Wfs20XmlQueryParameters(
                typeName,
                propertyTokens.Length == 0 ? null : propertyTokens.Length == 1 ? propertyTokens[0] : propertyTokens[index],
                srsName,
                filterTokens.Length == 0 ? null : filterTokens.Length == 1 ? filterTokens[0] : filterTokens[index],
                sortBy))
            .ToArray();
        return true;
    }

    private static string[] SplitKvpMultiValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var tokens = new List<string>();
        var depth = 0;
        var start = 0;
        var inTag = false;
        var closingTag = false;
        for (var index = 0; index < value.Length; index++)
        {
            switch (value[index])
            {
                case '<' when !inTag:
                    inTag = true;
                    closingTag = index + 1 < value.Length && value[index + 1] == '/';
                    break;
                case '>' when inTag:
                    if (value[index - 1] != '/' && value[index - 1] != '?')
                    {
                        depth += closingTag ? -1 : 1;
                    }
                    inTag = false;
                    break;
                case ';' when !inTag && depth == 0:
                    tokens.Add(value[start..index]);
                    start = index + 1;
                    break;
            }
        }

        tokens.Add(value[start..]);
        return tokens.Select(token => token.Trim()).ToArray();
    }

    private ValueTask<FeatureProviderQueryRouter.RegisteredQuery?> TryPrepareRegisteredQueryAsync(
        HttpContext context,
        WfsFeatureTypeDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        if (_providerQueryRouter is null || descriptor.Service is not { } service ||
            descriptor.Publication is not { } publication || descriptor.Snapshot is not { } snapshot ||
            context.RequestServices.GetService<IFieldMaskSource>() is not IRegisteredLayerMaskSource masks)
        {
            return default;
        }

        // Resolve policy scopes against the publication this request was authorized to read.
        ValidatedMetadataSnapshot.Remember(context, descriptor.Resource, snapshot);
        var layer = new MetadataV2ServiceLayerTriple(service, publication, descriptor.Resource)
        {
            Snapshot = snapshot,
            StorageLayerId = descriptor.StorageLayerId
        };
        return _providerQueryRouter.TryPrepareRegisteredQueryAsync(layer, masks, cancellationToken);
    }
}

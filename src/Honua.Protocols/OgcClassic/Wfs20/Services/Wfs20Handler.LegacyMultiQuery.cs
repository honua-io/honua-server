// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private sealed class LegacyMultiQueryContext
    {
        public required HttpContext HttpContext { get; init; }
        public required string Version { get; init; }
        public required ImmutableArray<WfsFeatureTypeDescriptor> PublishedTypes { get; init; }
        public required Wfs20XmlQueryParameters[] XmlQueries { get; init; }
        public required int Limit { get; init; }
        public string? Bbox { get; init; }
        public string? FeatureId { get; init; }
        public bool IsHitsRequest { get; init; }
        public WfsRequestFilters RequestFilters { get; init; }
    }

    private async Task<IResult> CreateLegacyUnknownTypesResultAsync(
        (HttpContext Context, string Version) target,
        string[] unknownTypes,
        CancellationToken cancellationToken)
    {
        if (await RequiresAuthenticationForWithheldTypesAsync(target.Context, unknownTypes, cancellationToken)
            .ConfigureAwait(false))
        {
            AccessPolicyHelpers.AppendAuthenticationChallenge(target.Context);
            return CreateLegacyWfsException(
                target.Version,
                "AccessDenied",
                AccessPolicyHelpers.AuthRequiredMessage,
                "typeName",
                StatusCodes.Status401Unauthorized);
        }

        return CreateLegacyWfsException(
            target.Version,
            "InvalidParameterValue",
            unknownTypes.Length == 1
                ? $"Unknown feature type '{unknownTypes[0]}'."
                : $"Unknown feature types: {string.Join(", ", unknownTypes.Select(type => $"'{type}'"))}.",
            "typeName");
    }

    private async Task<IResult> HandleLegacyMultiQueryGetFeatureAsync(
        LegacyMultiQueryContext request,
        CancellationToken cancellationToken)
    {
        if (ValidateLegacyQueryCount(request) is { } limitError)
        {
            return limitError;
        }

        var requestedTypes = request.XmlQueries
            .SelectMany(query => Wfs20Utilities.ParseTypeNames(query.TypeNames))
            .ToArray();
        var unknownTypes = GetUnknownRequestedFeatureTypes(request.PublishedTypes, requestedTypes);
        if (unknownTypes.Length > 0)
        {
            return await CreateLegacyUnknownTypesResultAsync(
                (request.HttpContext, request.Version), unknownTypes, cancellationToken).ConfigureAwait(false);
        }

        var maskedPublished = await MaskLegacyRequestedTypesAsync(request, requestedTypes, cancellationToken)
            .ConfigureAwait(false);
        var planSet = await BuildLegacyXmlQueryPlansAsync(maskedPublished, request, cancellationToken)
            .ConfigureAwait(false);
        return request.IsHitsRequest
            ? CreateLegacyFeatureCollectionResult(request.HttpContext, request.Version, [], planSet.TotalMatched, reportMatchedCount: true)
            : await BuildLegacyFeatureCollectionResultAsync(request.HttpContext, request.Version, planSet, cancellationToken)
                .ConfigureAwait(false);
    }

    private static IResult? ValidateLegacyQueryCount(LegacyMultiQueryContext request)
    {
        var requestedCount = request.XmlQueries.Sum(query =>
            ResolveRequestedFeatureTypes(request.PublishedTypes, Wfs20Utilities.ParseTypeNames(query.TypeNames)).Length);
        var maxQueries = MapLayerRequestLimit.ResolveForService(
            request.HttpContext.RequestServices, request.PublishedTypes.Length);
        return requestedCount <= maxQueries
            ? null
            : CreateLegacyWfsException(
                request.Version,
                "InvalidParameterValue",
                $"GetFeature may name at most {maxQueries.ToString(CultureInfo.InvariantCulture)} queries or feature types.",
                "typeName");
    }

    private async Task<ImmutableArray<WfsFeatureTypeDescriptor>> MaskLegacyRequestedTypesAsync(
        LegacyMultiQueryContext request,
        string[] requestedTypes,
        CancellationToken cancellationToken)
    {
        var requestedIds = ResolveRequestedFeatureTypes(request.PublishedTypes, requestedTypes)
            .Select(static featureType => featureType.Publication.Metadata.Id)
            .ToHashSet(StringComparer.Ordinal);
        var maskedPublished = await WithCallerMasksAsync(
            request.HttpContext,
            [.. request.PublishedTypes.Where(featureType => requestedIds.Contains(featureType.Publication.Metadata.Id))],
            cancellationToken).ConfigureAwait(false);
        var selectedTypes = request.XmlQueries
            .SelectMany(query => ResolveRequestedFeatureTypes(maskedPublished, Wfs20Utilities.ParseTypeNames(query.TypeNames)))
            .DistinctBy(static descriptor => descriptor.QualifiedName, StringComparer.Ordinal)
            .ToArray();
        RecordWfsLayerUsage(request.HttpContext, Wfs20Utilities.Operations.GetFeature, selectedTypes);
        return maskedPublished;
    }

    private async Task<LayerQueryPlanSet> BuildLegacyXmlQueryPlansAsync(
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes,
        LegacyMultiQueryContext request,
        CancellationToken cancellationToken)
    {
        WfsCqlFilterHelper.EnsureSingleExpressionForXmlQueries(request.RequestFilters.CqlFilter);
        var firstFilter = request.XmlQueries
            .Select(query => NormalizeLegacyFilterXml(query.Filter))
            .FirstOrDefault(filter => !string.IsNullOrWhiteSpace(filter));
        var perQueryCqlFilters = WfsCqlFilterHelper.ResolvePerTypeFilters(
            request.RequestFilters.CqlFilter, firstFilter, request.XmlQueries.Length);
        var budget = new PagingBudget { RemainingOffset = 0, RemainingCount = request.Limit };
        long totalMatched = 0;

        for (var queryIndex = 0; queryIndex < request.XmlQueries.Length; queryIndex++)
        {
            var xmlQuery = request.XmlQueries[queryIndex];
            var requestFilters = request.RequestFilters with { CqlFilter = perQueryCqlFilters?[queryIndex] };
            var normalizedFilter = NormalizeLegacyFilterXml(xmlQuery.Filter);
            var queryTypes = SelectRequestedFeatureTypes(
                publishedTypes,
                Wfs20Utilities.ParseTypeNames(xmlQuery.TypeNames),
                ResourceIdSelectingTypes(request.FeatureId, normalizedFilter));
            foreach (var featureType in queryTypes)
            {
                totalMatched += await AppendLegacyFeatureTypePlanAsync(
                    (featureType, queryTypes.Length > 1, xmlQuery, normalizedFilter, requestFilters, request),
                    budget,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return new LayerQueryPlanSet(budget.Plans.ToImmutableArray(), totalMatched);
    }

    private async Task<long> AppendLegacyFeatureTypePlanAsync(
        (WfsFeatureTypeDescriptor FeatureType, bool MultiType, Wfs20XmlQueryParameters Query, string? NormalizedFilter, WfsRequestFilters RequestFilters, LegacyMultiQueryContext Request) input,
        PagingBudget budget,
        CancellationToken cancellationToken)
    {
        var builtQuery = await BuildFeatureQueryWithProjectionAsync(
            new WfsFeatureQueryRequest
            {
                Descriptor = input.FeatureType,
                PropertyName = input.Query.PropertyName,
                SortBy = input.Query.SortBy,
                Bbox = input.Request.Bbox,
                Filter = input.NormalizedFilter,
                ResourceId = input.Request.FeatureId,
                SrsName = input.Query.SrsName,
                WfsVersion = input.Request.Version,
                RequestFilters = input.RequestFilters,
                ResourceIdMode = input.MultiType
                    ? ResourceIdMatchingMode.MultiTypeQualified
                    : ResourceIdMatchingMode.SingleType
            },
            cancellationToken).ConfigureAwait(false);
        var reader = await ResolveQueryReaderAsync(input.FeatureType, cancellationToken).ConfigureAwait(false);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(input.FeatureType.Publication);
        var layerMatched = await reader.CountAsync(input.FeatureType.StorageLayerId, builtQuery.Query, cancellationToken)
            .ConfigureAwait(false);
        TryAddPagingPlan(budget, new PagingPlanCandidate
        {
            FeatureType = input.FeatureType,
            BuiltQuery = builtQuery,
            LayerMatched = layerMatched,
            Reader = reader,
            SrsName = input.Query.SrsName,
            PropertyName = input.Query.PropertyName
        });
        return layerMatched;
    }
}

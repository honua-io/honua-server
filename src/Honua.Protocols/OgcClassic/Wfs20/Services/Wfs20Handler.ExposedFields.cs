// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private enum ResourceIdMatchingMode
    {
        SingleType,
        MultiTypeQualified
    }

    private sealed class WfsFeatureQueryRequest
    {
        public required WfsFeatureTypeDescriptor Descriptor { get; init; }
        public string? PropertyName { get; init; }
        public string? SortBy { get; init; }
        public string? Bbox { get; init; }
        public string? Filter { get; init; }
        public string? ResourceId { get; init; }
        public string? SrsName { get; init; }
        public string? WfsVersion { get; init; }
        public ResourceIdMatchingMode ResourceIdMode { get; init; }
    }

    private sealed class PagingPlanCandidate
    {
        public required WfsFeatureTypeDescriptor FeatureType { get; init; }
        public required WfsBuiltQuery BuiltQuery { get; init; }
        public required long LayerMatched { get; init; }
        public required IFeatureReader Reader { get; init; }
        public string? SrsName { get; init; }
        public string? PropertyName { get; init; }
    }

    private sealed class PagingBudget
    {
        public int RemainingOffset { get; set; }
        public int RemainingCount { get; set; }
        public List<LayerQueryPlan> Plans { get; } = [];
    }

    private readonly record struct WfsBuiltQuery(FeatureQuery Query, ImmutableArray<string>? RequestedOutFields);

    private readonly record struct FesFilterInput(string? Xml)
    {
        public string? WfsVersion { get; init; }
        public IReadOnlyDictionary<string, string>? FieldAliases { get; init; }
    }

    private static void TryAddPagingPlan(PagingBudget budget, PagingPlanCandidate candidate)
    {
        if (candidate.LayerMatched == 0)
        {
            return;
        }

        if (budget.RemainingOffset >= candidate.LayerMatched)
        {
            budget.RemainingOffset -= (int)Math.Min(budget.RemainingOffset, candidate.LayerMatched);
            return;
        }

        if (budget.RemainingCount <= 0)
        {
            return;
        }

        var layerOffset = budget.RemainingOffset;
        budget.RemainingOffset = 0;
        var availableCount = candidate.LayerMatched - layerOffset;
        var layerLimit = (int)Math.Min(budget.RemainingCount, Math.Min(availableCount, int.MaxValue));
        if (layerLimit <= 0)
        {
            return;
        }

        budget.Plans.Add(new LayerQueryPlan(
            candidate.FeatureType,
            candidate.BuiltQuery.Query with { Offset = layerOffset, Limit = layerLimit },
            candidate.LayerMatched,
            candidate.SrsName,
            candidate.Reader)
        {
            IncludeGeometry = ShouldProjectGeometry(candidate.FeatureType.Resource, candidate.PropertyName),
            RequestedOutFields = candidate.BuiltQuery.RequestedOutFields
        });
        budget.RemainingCount -= layerLimit;
    }

    private async ValueTask<WfsBuiltQuery> BuildFeatureQueryWithProjectionAsync(
        WfsFeatureQueryRequest request,
        CancellationToken cancellationToken)
    {
        var descriptor = request.Descriptor;
        var resource = descriptor.Resource;
        var fieldAliases = descriptor.Publication.FieldAliases;
        var exposed = OgcExposedFieldMapping.For(resource, fieldAliases);
        var projectedFields = ResolveProjectedFields(resource, request.PropertyName, fieldAliases);
        var sqlOutFields = projectedFields is { } requested && requested.Any(exposed.IsComputedName)
            ? null
            : projectedFields;
        var (normalizedFilter, normalizedResourceId) = NormalizeFilterInputs(request.Filter, request.ResourceId);
        var sqlFilter = await BuildSqlFilterAsync(request, normalizedFilter, cancellationToken).ConfigureAwait(false);
        var spatialFilter = await ParseBboxFilterForResourceAsync(new BboxQuery(request.Bbox, resource, request.WfsVersion), cancellationToken).ConfigureAwait(false);
        await EnsureServableBboxCrsAsync(spatialFilter, resource, cancellationToken).ConfigureAwait(false);
        var resourceIds = ParseResourceIds(
            normalizedResourceId,
            descriptor,
            request.ResourceIdMode == ResourceIdMatchingMode.SingleType,
            request.ResourceIdMode == ResourceIdMatchingMode.MultiTypeQualified);
        sqlFilter = resourceIds.MatchesNothing
            ? SqlFragmentHelpers.CombineSqlFilters(sqlFilter, FalseSqlFilter)
            : sqlFilter;
        var orderBy = ParseSortBy(resource, request.SortBy, fieldAliases);
        var outputSrid = await ResolveRequestedOutputSridAsync(resource, request.SrsName, cancellationToken).ConfigureAwait(false);
        var outputAxisOrder = await ResolveOutputAxisOrderAsync(request.SrsName, outputSrid, cancellationToken).ConfigureAwait(false);
        var queryAdapterResult = await _queryParameterAdapter.ConvertAsync(
            new Wfs20QueryRequest
            {
                SqlFilter = sqlFilter,
                ObjectIds = resourceIds.ObjectIds,
                OutFields = sqlOutFields,
                SpatialFilter = spatialFilter,
                OutputCrs = QueryCrs.Create(outputSrid, outputAxisOrder),
                OrderBy = orderBy
            },
            cancellationToken).ConfigureAwait(false);
        if (!queryAdapterResult.IsSuccess || queryAdapterResult.Query == null)
        {
            throw new ArgumentException(queryAdapterResult.ErrorMessage ?? "Invalid WFS query parameters.");
        }

        var unifiedQuery = _queryProcessor.OptimizeQuery(queryAdapterResult.Query.Value, resource);
        var validation = _queryProcessor.ValidateQuery(unifiedQuery, resource);
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage ?? "Invalid WFS query parameters.");
        }

        var built = _queryProcessor.ToFeatureQuery(unifiedQuery, resource) with
        {
            // Providers may interpret empty OutFields as all columns. Preserve an
            // explicit geometry-only projection through the shared exclusion flag.
            ExcludeAttributes = projectedFields is { Length: 0 }
        };
        return new WfsBuiltQuery(built, projectedFields);
    }

    private async ValueTask<SqlFragment?> BuildSqlFilterAsync(
        WfsFeatureQueryRequest request,
        string? normalizedFilter,
        CancellationToken cancellationToken)
    {
        var cqlFilter = WfsCqlFilterHelper.Current;
        if (!string.IsNullOrWhiteSpace(cqlFilter))
        {
            return WfsCqlFilterHelper.Translate((_filterExpressionService, _logger), request.Descriptor.Resource, (cqlFilter, normalizedFilter));
        }

        return await TranslateFesFilterAsync(
            request.Descriptor.Resource,
            new FesFilterInput(normalizedFilter)
            {
                WfsVersion = request.WfsVersion,
                FieldAliases = request.Descriptor.Publication.FieldAliases
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<SqlFragment?> TranslateFesFilterAsync(
        MetadataV2Object resource,
        FesFilterInput filter,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(filter.Xml))
        {
            return null;
        }

        var visibleResource = resource with
        {
            SchemaFields = resource.SchemaFields.Where(field => !field.Hidden).ToArray()
        };
        var defaultSrid = visibleResource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var parsedFilter = Fes20Parser.ParseFilterDocument(filter.Xml);
        var filterElement = IsWfs10(filter.WfsVersion)
            ? parsedFilter
            : await ToggleOfficialAxisOrderAsync(parsedFilter, defaultSrid, cancellationToken).ConfigureAwait(false);
        var expression = ParseAndNormalizeFesExpression(visibleResource, filter, defaultSrid, filterElement);
        var translation = _filterExpressionService.Translate(expression, visibleResource);
        return translation.IsSuccess
            ? translation.SqlFilter
            : throw new ArgumentException(translation.ErrorMessage ?? "Invalid filter expression.");
    }

    private static FilterExpression ParseAndNormalizeFesExpression(
        MetadataV2Object resource,
        FesFilterInput filter,
        int defaultSrid,
        System.Xml.Linq.XElement filterElement)
    {
        var expression = Fes20Parser.ParseFilter(filterElement, defaultSrid);
        expression = FilterExpressionHelpers.NormalizeFilterPropertyReferences(
            expression,
            resource,
            propertyName => WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, propertyName)
            {
                AllowGeometryAlias = true,
                FieldAliases = filter.FieldAliases
            }));

        return FilterExpressionHelpers.IsBooleanFilterExpression(expression)
            ? expression
            : throw new ArgumentException("FILTER expression must be a boolean predicate.");
    }
}

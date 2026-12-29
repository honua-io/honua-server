// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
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
        public string? CqlFilter { get; init; }
        public string? ViewParams { get; init; }
        public string? ViewParamsError { get; init; }
        public ResourceIdMatchingMode ResourceIdMode { get; init; }
    }

    private sealed class PagingPlanCandidate
    {
        public required WfsFeatureTypeDescriptor FeatureType { get; init; }
        public required WfsBuiltQuery BuiltQuery { get; init; }
        public required long LayerMatched { get; init; }
        public required IFeatureReader Reader { get; init; }
        public ImmutableArray<Feature> FirstPage { get; init; }
        public string? SrsName { get; init; }
        public string? PropertyName { get; init; }
    }

    private sealed class PagingBudget
    {
        public int RemainingOffset { get; set; }
        public int RemainingCount { get; set; }
        public List<LayerQueryPlan> Plans { get; } = [];
    }

    private sealed record WfsBuiltQuery(FeatureQuery Query, ImmutableArray<string>? RequestedOutFields)
    {
        public FeatureQuery RequestedQuery => Query with { OutFields = RequestedOutFields ?? Query.OutFields };
    }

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
            IncludeGeometry = ShouldProjectGeometry(candidate.FeatureType, candidate.PropertyName),
            FirstPage = candidate.FirstPage,
            RequestedOutFields = candidate.BuiltQuery.RequestedOutFields
        });
        budget.RemainingCount -= layerLimit;
    }

    private sealed class ResolvedWfsQueryParts
    {
        public required MetadataV2Object Resource { get; init; }
        public required SqlFragment? SqlFilter { get; init; }
        public required ImmutableArray<long>? ObjectIds { get; init; }
        public required ImmutableArray<string>? SqlOutFields { get; init; }
        public required ImmutableArray<string>? ProjectedFields { get; init; }
        public required SpatialFilter? SpatialFilter { get; init; }
        public required ImmutableArray<OrderByClause>? OrderBy { get; init; }
        public required string? SrsName { get; init; }
        public SqlQueryParameterValues? SqlQueryParameters { get; init; }
    }

    private static SqlQueryParameterValues? ResolveWfsSqlQueryParameters(
        WfsFeatureTypeDescriptor descriptor,
        WfsRequestFilters filters)
    {
        if (filters.ViewParamsError is { } requestError)
        {
            throw new WfsQueryException("InvalidParameterValue", requestError, "viewparams");
        }

        var binding = descriptor.Snapshot.ResolveStorageBinding(descriptor.Publication);
        var resolution = SqlQueryRequestParameters.ResolveViewParams(binding, filters.ViewParams);
        if (!resolution.IsValid)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                resolution.ErrorMessage ?? "Invalid VIEWPARAMS parameter.",
                "viewparams");
        }

        return resolution.Parameters;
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
        var sqlOutFields = projectedFields is { } requested && exposed.IncludesComputedField(requested)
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
        var sqlQueryParameters = ResolveWfsSqlQueryParameters(
            descriptor, new WfsRequestFilters(request.CqlFilter, request.ViewParams, request.ViewParamsError));
        return await ConvertAndBuildFeatureQueryAsync(new ResolvedWfsQueryParts
        {
            Resource = resource,
            SqlFilter = sqlFilter,
            ObjectIds = resourceIds.ObjectIds,
            SqlOutFields = sqlOutFields,
            ProjectedFields = projectedFields,
            SpatialFilter = spatialFilter,
            OrderBy = ParseSortBy(resource, request.SortBy, fieldAliases),
            SrsName = request.SrsName,
            SqlQueryParameters = sqlQueryParameters
        }, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WfsBuiltQuery> ConvertAndBuildFeatureQueryAsync(
        ResolvedWfsQueryParts parts,
        CancellationToken cancellationToken)
    {
        var outputSrid = await ResolveRequestedOutputSridAsync(parts.Resource, parts.SrsName, cancellationToken).ConfigureAwait(false);
        var outputAxisOrder = await ResolveOutputAxisOrderAsync(parts.SrsName, outputSrid, cancellationToken).ConfigureAwait(false);
        var queryAdapterResult = await _queryParameterAdapter.ConvertAsync(
            new Wfs20QueryRequest
            {
                SqlFilter = parts.SqlFilter,
                ObjectIds = parts.ObjectIds,
                OutFields = parts.SqlOutFields,
                SpatialFilter = parts.SpatialFilter,
                OutputCrs = QueryCrs.Create(outputSrid, outputAxisOrder),
                OrderBy = parts.OrderBy
            },
            cancellationToken).ConfigureAwait(false);
        if (!queryAdapterResult.IsSuccess || queryAdapterResult.Query == null)
        {
            throw new ArgumentException(queryAdapterResult.ErrorMessage ?? "Invalid WFS query parameters.");
        }

        var unifiedQuery = _queryProcessor.OptimizeQuery(queryAdapterResult.Query.Value, parts.Resource);
        var validation = _queryProcessor.ValidateQuery(unifiedQuery, parts.Resource);
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage ?? "Invalid WFS query parameters.");
        }

        var built = _queryProcessor.ToFeatureQuery(unifiedQuery, parts.Resource) with
        {
            ExcludeAttributes = parts.ProjectedFields is { Length: 0 },
            SqlQueryParameters = parts.SqlQueryParameters
        };
        return new WfsBuiltQuery(built, parts.ProjectedFields);
    }

    private async ValueTask<SqlFragment?> BuildSqlFilterAsync(
        WfsFeatureQueryRequest request,
        string? normalizedFilter,
        CancellationToken cancellationToken)
    {
        var cqlFilter = request.CqlFilter;
        if (!string.IsNullOrWhiteSpace(cqlFilter))
        {
            var fields = new OgcClassicFilterFields(request.Descriptor.Resource, request.Descriptor.Publication.FieldAliases);
            return WfsCqlFilterHelper.Translate((_filterExpressionService, _logger), fields, (cqlFilter, normalizedFilter));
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

        var fields = new OgcClassicFilterFields(resource, filter.FieldAliases);
        var visibleResource = fields.Resource;
        var defaultSrid = visibleResource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var parsedFilter = Fes20Parser.ParseFilterDocument(filter.Xml);
        var filterElement = IsWfs10(filter.WfsVersion)
            ? RestateWfs10Filter(parsedFilter, defaultSrid)
            : await ToggleOfficialAxisOrderAsync(parsedFilter, defaultSrid, cancellationToken).ConfigureAwait(false);
        var expression = ParseAndNormalizeFesExpression(filterElement, defaultSrid, fields);
        var translation = _filterExpressionService.Translate(expression, visibleResource);
        return translation.IsSuccess
            ? translation.SqlFilter
            : throw new ArgumentException(translation.ErrorMessage ?? "Invalid filter expression.");
    }

    private static FilterExpression ParseAndNormalizeFesExpression(
        System.Xml.Linq.XElement filterElement, int defaultSrid, OgcClassicFilterFields fields)
    {
        var expression = Fes20Parser.ParseFilter(filterElement, defaultSrid);
        expression = WfsPropertyNameResolver.ResolveFilterProperties(expression, fields, OgcClassicFilterSyntax.Fes);

        return FilterExpressionHelpers.IsBooleanFilterExpression(expression)
            ? expression
            : throw new ArgumentException("FILTER expression must be a boolean predicate.");
    }
}

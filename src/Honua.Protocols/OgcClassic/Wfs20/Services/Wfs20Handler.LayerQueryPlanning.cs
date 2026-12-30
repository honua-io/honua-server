// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private readonly record struct LayerPage(int Offset, int Count, string? ResultsFormat = null);

    private readonly record struct LayerQueryRequest(LayerPage Page)
    {
        public FeatureProviderQueryRouter.RegisteredQuery? Registration { get; init; }
        public IFeatureReader? ResolvedReader { get; init; }
        public string? PropertyName { get; init; }
        public string? SortBy { get; init; }
        public string? Bbox { get; init; }
        public string? Filter { get; init; }
        public string? ResourceId { get; init; }
        public string? SrsName { get; init; }
        public string? WfsVersion { get; init; }

        public WfsFeatureQueryRequest ForType(WfsFeatureTypeDescriptor featureType, ResourceIdMatchingMode mode)
            => new()
            {
                Descriptor = featureType,
                PropertyName = PropertyName,
                SortBy = SortBy,
                Bbox = Bbox,
                Filter = Filter,
                ResourceId = ResourceId,
                SrsName = SrsName,
                WfsVersion = WfsVersion,
                ResourceIdMode = mode
            };
    }

    private readonly record struct LayerMatches(WfsFeatureTypeDescriptor Descriptor, WfsBuiltQuery BuiltQuery, IFeatureReader Reader)
    {
        public required long Count { get; init; }
        public ImmutableArray<Feature> Rows { get; init; }
    }

    private bool CanReadExactFirstPage(int typeCount, LayerPage page)
        => typeCount == 1 && _wfs20Options.NumberMatchedPolicy == Wfs20NumberMatchedPolicy.Exact &&
            page is { Offset: 0, Count: > 0, ResultsFormat: Wfs20Utilities.OutputFormats.Json or Wfs20Utilities.OutputFormats.GeoJson };

    private async Task<LayerQueryPlanSet> BuildLayerQueryPlansAsync(
        IReadOnlyList<WfsFeatureTypeDescriptor> featureTypes,
        LayerQueryRequest request,
        CancellationToken cancellationToken)
    {
        var perTypeCqlFilters = WfsCqlFilterHelper.ResolvePerTypeFilters(WfsCqlFilterHelper.Current, request.Filter, featureTypes.Count);
        var canReadFirstPage = CanReadExactFirstPage(featureTypes.Count, request.Page);

        // A qualified RESOURCEID only constrains its own type in a multi-type request.
        var mode = featureTypes.Count == 1 ? ResourceIdMatchingMode.SingleType : ResourceIdMatchingMode.MultiTypeQualified;

        // Count independently, then distribute the shared page in request order.
        var indexedFeatureTypes = featureTypes.Select((featureType, index) => (featureType, index)).ToArray();
        var perTypeResults = await RequestFanOut.SelectAsync(indexedFeatureTypes, async (entry, typeCancellation) =>
        {
            var (featureType, index) = entry;
            using var typeCqlScope = WfsCqlFilterHelper.BeginScope(perTypeCqlFilters?[index]);
            var builtQuery = await BuildFeatureQueryWithProjectionAsync(request.ForType(featureType, mode), typeCancellation)
                .ConfigureAwait(false);
            var reader = request.ResolvedReader ??
                await ResolveQueryReaderAsync(featureType, typeCancellation, request.Registration).ConfigureAwait(false);
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(featureType.Publication);
            if (canReadFirstPage && reader is IPagedFeatureReader pages && reader is not IGeoJsonFeatureStore)
            {
                var firstPage = builtQuery.Query with { Offset = 0, Limit = request.Page.Count };
                if (pages.PrefersExactFirstPage(firstPage))
                {
                    var result = await reader.QueryAsync(featureType.StorageLayerId, firstPage, typeCancellation).ConfigureAwait(false);
                    return new LayerMatches(featureType, builtQuery, reader) { Count = result.TotalCount, Rows = result.Items };
                }
            }

            var layerMatched = await reader.CountAsync(featureType.StorageLayerId, builtQuery.Query, typeCancellation).ConfigureAwait(false);
            return new LayerMatches(featureType, builtQuery, reader) { Count = layerMatched };
        }, cancellationToken).ConfigureAwait(false);
        return BuildLayerPagePlans(perTypeResults, request);
    }

    // Counts across layers have independent snapshots. Concurrent edits can shift page boundaries.
    private static LayerQueryPlanSet BuildLayerPagePlans(LayerMatches[] matches, LayerQueryRequest request)
    {
        var budget = new PagingBudget { RemainingOffset = request.Page.Offset, RemainingCount = request.Page.Count };
        long totalMatched = 0;
        foreach (var match in matches)
        {
            totalMatched += match.Count;
            TryAddPagingPlan(budget, new PagingPlanCandidate
            {
                FeatureType = match.Descriptor,
                BuiltQuery = match.BuiltQuery,
                LayerMatched = match.Count,
                Reader = match.Reader,
                SrsName = request.SrsName,
                PropertyName = request.PropertyName,
                FirstPage = match.Rows
            });
        }

        var csvProjections = matches
            .Select(static match => new WfsCsvProjection(match.Descriptor, match.BuiltQuery.RequestedOutFields ?? match.BuiltQuery.Query.OutFields))
            .ToArray();
        return new LayerQueryPlanSet(budget.Plans.ToImmutableArray(), totalMatched)
        {
            CsvColumns = BuildCsvColumns(csvProjections)
        };
    }

    private readonly record struct WfsCsvProjection(
        WfsFeatureTypeDescriptor Descriptor,
        ImmutableArray<string>? OutFields);

    private static WfsCsvColumns BuildCsvColumns(IReadOnlyList<WfsCsvProjection> projections)
    {
        var headers = projections
            .SelectMany(GetExposedCsvFieldNames)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var includeGeometry = projections.Any(static projection => HasGeometry(projection.Descriptor.Resource));
        return new WfsCsvColumns(headers) { IncludeGeometry = includeGeometry };
    }

    private static IEnumerable<string> GetExposedCsvFieldNames(WfsCsvProjection projection)
    {
        var resource = projection.Descriptor.Resource;
        var exposed = OgcExposedFieldMapping.For(resource, projection.Descriptor.Publication.FieldAliases);
        return GetProjectedAttributeFields(resource, projection.OutFields)
            .Select(exposed.ExposedNameOf);
    }

    private static WfsCsvShape CreateAlignedCsvShape(
        WfsFeatureTypeDescriptor descriptor,
        MetadataV2Field[] fields,
        WfsCsvColumns columns)
    {
        var byName = new Dictionary<string, MetadataV2Field>(fields.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            byName[field.Name] = field;
        }

        var alignedFields = columns.AttributeHeaders.Select(header => byName.GetValueOrDefault(header)).ToArray();
        return new WfsCsvShape(descriptor, alignedFields) { IncludeGeometry = columns.IncludeGeometry };
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.GeoJson;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features.Services;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesQueryHandler
{
    private readonly record struct ExposedFieldApplication(
        IReadOnlyDictionary<string, object?> SourceAttributes,
        OgcExposedFieldMapping ExposedFields,
        ImmutableHashSet<string>? ProjectedProperties);

    private readonly record struct OgcFeatureProjection
    {
        public required MetadataV2Object Resource { get; init; }
        public required AxisOrder AxisOrder { get; init; }
        public required OgcFeaturesGeometryServices GeometryServices { get; init; }
        public ImmutableHashSet<string>? ProjectedProperties { get; init; }
        public ImmutableArray<Link>? Links { get; init; }
        public GeoJsonFeatureBaseBuilder.PreparedSchema? Schema { get; init; }
        public OgcExposedFieldMapping? ExposedFields { get; init; }
    }

    private static FeatureQuery WidenOutFieldsForComputed(FeatureQuery query, OgcExposedFieldMapping exposedFields)
        => query.OutFields is { } outFields && exposedFields.IncludesComputedField(outFields)
            ? query with { OutFields = null }
            : query;

    private static FeatureQuery EnsureGmlOutFields(
        FeatureQuery query,
        MetadataV2Object resource,
        string outputFormat)
    {
        if (query.OutFields != null || !string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase))
        {
            return query;
        }

        // Keep the request projection separate so default GML can still stream.
        return query with
        {
            OutFields = resource.SchemaFields
                .Where(field => !field.Hidden &&
                                !OgcExposedFieldMapping.IsComputed(field) &&
                                field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
                .Select(field => field.Name)
                .ToImmutableArray()
        };
    }

    private static GeoJsonFeature ToOgcFeature(Feature feature, OgcFeatureProjection projection)
    {
        var ogcFeature = OmitHiddenIdentifierProperty(OgcGeoJsonFeatureBuilder.Create(
            feature,
            projection.Resource,
            projection.AxisOrder,
            projection.GeometryServices,
            projection.ProjectedProperties,
            links: projection.Links,
            schema: projection.Schema), projection.Resource, projection.Schema);
        return projection.ExposedFields is { HasAliasesOrComputed: true }
            ? ApplyExposedFields(ogcFeature, new ExposedFieldApplication(
                feature.Attributes,
                projection.ExposedFields,
                projection.ProjectedProperties))
            : ogcFeature;
    }

    private static GeoJsonFeature ToOgcFeature(EncodedGeoJsonFeature feature, OgcFeatureProjection projection)
    {
        var ogcFeature = OmitHiddenIdentifierProperty(OgcGeoJsonFeatureBuilder.Create(
            feature,
            projection.Resource,
            projection.AxisOrder,
            projection.GeometryServices,
            projection.ProjectedProperties,
            links: projection.Links,
            schema: projection.Schema), projection.Resource, projection.Schema);
        return projection.ExposedFields is { HasAliasesOrComputed: true }
            ? ApplyExposedFields(ogcFeature, new ExposedFieldApplication(
                feature.Attributes,
                projection.ExposedFields,
                projection.ProjectedProperties))
            : ogcFeature;
    }

    private static GeoJsonFeature ApplyExposedFields(
        GeoJsonFeature ogcFeature,
        ExposedFieldApplication application)
        => application.ExposedFields.ApplyTo(ogcFeature, application.SourceAttributes, application.ProjectedProperties);

    private enum SingleItemLoadError
    {
        None,
        ProjectionFailed,
        Retry
    }

    private sealed class SingleItemLoadInput
    {
        public required OgcFeatureIdentifierResolver.ResolvedFeature ResolvedFeature { get; init; }
        public required IFeatureReader FeatureReader { get; init; }
        public required int LayerId { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required long ObjectId { get; init; }
        public string? HiddenIdAttribute { get; init; }
        public required int ResourceSrid { get; init; }
        public required CrsDefinition CrsDefinition { get; init; }
    }

    private readonly record struct SingleItemLoadResult
    {
        public SingleItemLoadError ErrorKind { get; init; }
        public Feature Response { get; init; }
        public Feature Entity { get; init; }
    }

    [RequiresPublishedLayerScope]
    private static async Task<SingleItemLoadResult> LoadSingleItemFeaturesAsync(
        SingleItemLoadInput input,
        CancellationToken cancellationToken)
    {
        if (input.CrsDefinition.Srid == input.ResourceSrid)
        {
            var loaded = input.ResolvedFeature.IsStorageSnapshot && input.HiddenIdAttribute is null
                ? input.ResolvedFeature.Feature
                : await OgcFeaturesResponseHelpers.LoadFeatureForResponseAsync(
                    input.FeatureReader, input.LayerId, input.Resource, input.ObjectId, input.CrsDefinition, cancellationToken)
                    .ConfigureAwait(false);
            return loaded.HasValue
                ? new SingleItemLoadResult { Response = loaded.Value, Entity = loaded.Value }
                : new SingleItemLoadResult { ErrorKind = SingleItemLoadError.ProjectionFailed };
        }

        var consistent = await OgcFeaturesResponseHelpers.LoadProjectedConsistentWithStorageAsync(
            new OgcFeatureReadTarget
            {
                FeatureReader = input.FeatureReader,
                LayerId = input.LayerId,
                Resource = input.Resource,
                ObjectId = input.ObjectId
            },
            input.CrsDefinition,
            cancellationToken).ConfigureAwait(false);
        if (consistent.Status == ConsistentFeatureReadStatus.NotFound || consistent.Response is null)
        {
            return new SingleItemLoadResult { ErrorKind = SingleItemLoadError.ProjectionFailed };
        }

        return consistent.Status == ConsistentFeatureReadStatus.Found && consistent.Storage is not null
            ? new SingleItemLoadResult { Response = consistent.Response.Value, Entity = consistent.Storage.Value }
            : new SingleItemLoadResult { ErrorKind = SingleItemLoadError.Retry };
    }

    private readonly record struct NativeGmlOutcome(IResult? Result)
    {
        public bool Handled { get; init; }
    }

    private sealed class SingleItemGmlInput
    {
        public IGmlFeatureStore? Store { get; init; }
        public required HttpContext Context { get; init; }
        public required IETagService ETagService { get; init; }
        public required int LayerId { get; init; }
        public required long ObjectId { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public string? EntityETag { get; init; }
        public string? HiddenIdAttribute { get; init; }
        public required int ResourceSrid { get; init; }
        public required CrsDefinition CrsDefinition { get; init; }
    }

    [RequiresPublishedLayerScope]
    private static async Task<NativeGmlOutcome> QuerySingleItemGmlIfNativeAsync(
        SingleItemGmlInput input,
        CancellationToken cancellationToken)
    {
        if (input.Store is null)
        {
            return default;
        }

        var query = new FeatureQuery
        {
            ObjectIds = ImmutableArray.Create(input.ObjectId),
            OutFields = ResolveCsvFieldNames(input.Resource, null).ToImmutableArray(),
            PublicIdAttributeName = input.HiddenIdAttribute,
            Limit = 1,
            SpatialReferenceSrid = input.ResourceSrid,
            OutputSrid = input.CrsDefinition.Srid,
            OutputAxisOrder = input.CrsDefinition.AxisOrder
        };
        var gmlResult = await input.Store.QueryGmlAsync(input.LayerId, query, cancellationToken).ConfigureAwait(false);
        if (gmlResult.Items.IsDefaultOrEmpty)
        {
            return new NativeGmlOutcome(null) { Handled = true };
        }

        var gml = OgcResponseFormatter.BuildGmlSingleFeature(
            gmlResult.Items[0],
            input.CrsDefinition.Uri,
            input.CrsDefinition.AxisOrder,
            GetHiddenFields(input.Resource));
        var result = string.IsNullOrWhiteSpace(input.EntityETag)
            ? Results.Text(gml, MediaTypes.Gml)
            : ResponseCacheUtilities.CreateResultFromCachedResponse(
                input.Context,
                new CachedResponse(Encoding.UTF8.GetBytes(gml), MediaTypes.Gml, input.EntityETag),
                input.ETagService);
        return new NativeGmlOutcome(result) { Handled = true };
    }

    private sealed class SingleItemOgcFeatureInput
    {
        public required Feature ResponseFeature { get; init; }
        public OgcFeatureLinkTemplate? LinkTemplate { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required AxisOrder AxisOrder { get; init; }
        public required OgcExposedFieldMapping ExposedFields { get; init; }
    }

    private sealed class SingleItemCacheInput
    {
        public required HttpContext Context { get; init; }
        public required GeoJsonFeature OgcFeature { get; init; }
        public required string OutputFormat { get; init; }
        public required string EntityETag { get; init; }
        public required bool CanCache { get; init; }
        public required string? CacheKey { get; init; }
        public required TimeSpan CacheTtl { get; init; }
    }

    private GeoJsonFeature BuildSingleItemOgcFeature(SingleItemOgcFeatureInput input)
    {
        var featureLinks = input.LinkTemplate?.Build(
            OgcFeatureIdentifierResolver.FormatPublicId(input.ResponseFeature, input.Resource));
        return ToOgcFeature(input.ResponseFeature, new OgcFeatureProjection
        {
            Resource = input.Resource,
            AxisOrder = input.AxisOrder,
            GeometryServices = _geometryServices,
            Links = featureLinks,
            ExposedFields = input.ExposedFields
        });
    }

    private async Task<IResult> CreateCachedSingleItemResultAsync(
        SingleItemCacheInput input,
        CancellationToken cancellationToken)
    {
        var contentType = string.Equals(input.OutputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase)
            ? MediaTypes.GeoJson
            : MediaTypes.Json;
        var payload = JsonSerializer.SerializeToUtf8Bytes(input.OgcFeature, OgcJsonContext.Default.GeoJsonFeature);
        var cachedResponse = new CachedResponse(payload, contentType, input.EntityETag);
        if (input.CanCache && input.CacheKey != null && ResponseCacheUtilities.ShouldCache(input.Context, _cacheOptions))
        {
            await _responseCache.SetAsync(input.CacheKey, cachedResponse, input.CacheTtl, cancellationToken);
        }

        return ResponseCacheUtilities.CreateResultFromCachedResponse(input.Context, cachedResponse, _etagService);
    }

    private sealed class SingleItemTextFormat
    {
        public required HttpContext Context { get; init; }
        public required IETagService ETagService { get; init; }
        public required string EntityETag { get; init; }
        public required GeoJsonFeature Feature { get; init; }
        public required string OutputFormat { get; init; }
        public required CrsDefinition CrsDefinition { get; init; }
        public required MetadataV2Object CallerResource { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required OgcExposedFieldMapping ExposedFields { get; init; }
    }

    private sealed class SingleItemFormatResultInput
    {
        public required HttpContext Context { get; init; }
        public required GeoJsonFeature Feature { get; init; }
        public required string OutputFormat { get; init; }
        public required string EntityETag { get; init; }
    }

    private sealed class SingleItemResponseContext
    {
        public required HttpContext Context { get; init; }
        public required string CollectionId { get; init; }
        public required string FeatureId { get; init; }
        public required string OutputFormat { get; init; }
        public string? CacheBaseUrl { get; init; }
        public required CrsDefinition CrsDefinition { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required MetadataV2Object CallerResource { get; init; }
        public required OgcExposedFieldMapping ExposedFields { get; init; }
        public required SingleItemLoadResult LoadedFeatures { get; init; }
        public required bool CacheableFormat { get; init; }
        public required bool CanCache { get; init; }
        public string? CacheKey { get; init; }
        public required TimeSpan CacheTtl { get; init; }
    }

    private async Task<IResult> FormatSingleItemResponseAsync(
        SingleItemResponseContext input,
        CancellationToken cancellationToken)
    {
        var entityETag = OgcFeatureEntityTag.Compute(input.LoadedFeatures.Entity, _etagService, input.CallerResource);
        var linkTemplate = OgcFeatureLinkTemplate.Create(input.Context.Request, new(input.CollectionId, input.OutputFormat), input.CacheBaseUrl);
        var ogcFeature = BuildSingleItemOgcFeature(new SingleItemOgcFeatureInput
        {
            ResponseFeature = input.LoadedFeatures.Response,
            LinkTemplate = _ogcFeaturesOptions.IncludeFeatureLinks ? linkTemplate : null,
            Resource = input.Resource,
            AxisOrder = input.CrsDefinition.AxisOrder,
            ExposedFields = input.ExposedFields
        });

        if (string.Equals(input.OutputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(input.OutputFormat, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase))
        {
            AppendLinkHeaders(input.Context, linkTemplate.Build(input.FeatureId));
            return FormatSingleItemTextResult(CreateTextFormat(input, ogcFeature, entityETag));
        }

        return input.CacheableFormat
            ? await CreateCachedSingleItemResultAsync(CreateCacheInput(input, ogcFeature, entityETag), cancellationToken).ConfigureAwait(false)
            : CreateTaggedSingleItemResult(new SingleItemFormatResultInput
            {
                Context = input.Context,
                Feature = ogcFeature,
                OutputFormat = input.OutputFormat,
                EntityETag = entityETag
            });
    }

    private SingleItemTextFormat CreateTextFormat(SingleItemResponseContext input, GeoJsonFeature feature, string entityETag) => new()
    {
        Context = input.Context,
        ETagService = _etagService,
        EntityETag = entityETag,
        Feature = feature,
        OutputFormat = input.OutputFormat,
        CrsDefinition = input.CrsDefinition,
        CallerResource = input.CallerResource,
        Resource = input.Resource,
        ExposedFields = input.ExposedFields
    };

    private static SingleItemCacheInput CreateCacheInput(SingleItemResponseContext input, GeoJsonFeature feature, string entityETag) => new()
    {
        Context = input.Context,
        OgcFeature = feature,
        OutputFormat = input.OutputFormat,
        EntityETag = entityETag,
        CanCache = input.CanCache,
        CacheKey = input.CacheKey,
        CacheTtl = input.CacheTtl
    };

    private static IResult FormatSingleItemTextResult(SingleItemTextFormat format)
    {
        string body;
        string contentType;
        if (string.Equals(format.OutputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase))
        {
            body = OgcResponseFormatter.BuildGmlSingleFeature(
                format.Feature, format.CrsDefinition.Uri, format.CrsDefinition.AxisOrder);
            contentType = MediaTypes.Gml;
        }
        else
        {
            var fieldNames = ResolveExposedCsvFieldNames(format.CallerResource, null, format.ExposedFields);
            body = OgcResponseFormatter.BuildCsvResponse(
                [format.Feature], fieldNames, format.ExposedFields.ExposedIdentifierName(format.Resource));
            contentType = MediaTypes.Csv;
        }

        var cached = new CachedResponse(Encoding.UTF8.GetBytes(body), contentType, format.EntityETag);
        return ResponseCacheUtilities.CreateResultFromCachedResponse(format.Context, cached, format.ETagService);
    }

    private IResult CreateTaggedSingleItemResult(SingleItemFormatResultInput input)
    {
        if (string.Equals(input.OutputFormat, MediaTypes.Html, StringComparison.OrdinalIgnoreCase))
        {
            var json = JsonSerializer.Serialize(input.Feature, OgcJsonContext.Default.GeoJsonFeature);
            var html = OgcResponseFormatter.BuildHtmlDocument("Feature", json);
            var cached = new CachedResponse(Encoding.UTF8.GetBytes(html), MediaTypes.Html, input.EntityETag);
            return ResponseCacheUtilities.CreateResultFromCachedResponse(input.Context, cached, _etagService);
        }

        var contentType = string.Equals(input.OutputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase)
            ? MediaTypes.GeoJson
            : MediaTypes.Json;
        var payload = JsonSerializer.SerializeToUtf8Bytes(input.Feature, OgcJsonContext.Default.GeoJsonFeature);
        var jsonCached = new CachedResponse(payload, contentType, input.EntityETag);
        return ResponseCacheUtilities.CreateResultFromCachedResponse(input.Context, jsonCached, _etagService);
    }

    private static string[] ResolveExposedCsvFieldNames(
        MetadataV2Object resource,
        ImmutableHashSet<string>? projectedProperties,
        OgcExposedFieldMapping exposedFields)
    {
        if (!exposedFields.HasAliasesOrComputed)
        {
            return ResolveCsvFieldNames(resource, projectedProperties);
        }

        var names = new List<string>();
        foreach (var field in resource.SchemaFields)
        {
            if (field.Hidden || field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
            {
                continue;
            }

            if (projectedProperties is null || projectedProperties.Contains(field.Name))
            {
                names.Add(exposedFields.ExposedNameOf(field));
            }
        }

        return names.ToArray();
    }
}

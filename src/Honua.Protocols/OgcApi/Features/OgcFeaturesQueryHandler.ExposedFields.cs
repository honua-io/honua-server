// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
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

    private sealed class OgcFeatureProjection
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
        => exposedFields.ComputedFields.Count > 0 &&
           query.OutFields is { } outFields &&
           outFields.Any(exposedFields.IsComputedName)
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
    {
        var (sourceAttributes, exposedFields, projectedProperties) = application;
        var filtered = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in ogcFeature.Properties)
        {
            var targetName = exposedFields.FindField(key) is { } field ? exposedFields.ExposedNameOf(field) : key;
            if (projectedProperties is null || projectedProperties.Contains(key) || projectedProperties.Contains(targetName))
            {
                filtered[targetName] = value;
            }
        }

        var computed = exposedFields.ProjectProperties(sourceAttributes, projectedProperties);
        foreach (var computedField in exposedFields.ComputedFields)
        {
            var exposedName = exposedFields.ExposedNameOf(computedField);
            if (computed.TryGetValue(exposedName, out var computedValue))
            {
                filtered[exposedName] = computedValue;
            }
        }

        return ogcFeature with { Properties = filtered };
    }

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
        public required int LayerId { get; init; }
        public required long ObjectId { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public string? HiddenIdAttribute { get; init; }
        public required int ResourceSrid { get; init; }
        public required CrsDefinition CrsDefinition { get; init; }
    }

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
        return new NativeGmlOutcome(Results.Text(gml, MediaTypes.Gml)) { Handled = true };
    }

    private sealed class SingleItemOgcFeatureInput
    {
        public required Feature ResponseFeature { get; init; }
        public required HttpRequest Request { get; init; }
        public required string CollectionId { get; init; }
        public required string OutputFormat { get; init; }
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
        var responseFeatureId = OgcFeatureIdentifierResolver.FormatPublicId(input.ResponseFeature, input.Resource);
        ImmutableArray<Link>? featureLinks = _ogcFeaturesOptions.IncludeFeatureLinks
            ? OgcFeaturesUtilities.BuildFeatureLinks(input.Request, input.CollectionId, responseFeatureId, input.OutputFormat)
            : null;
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
        var representationETag = OgcFeatureEntityTag.ComputeRepresentation(payload, input.EntityETag, _etagService);
        var cachedResponse = new CachedResponse(payload, contentType, representationETag);
        if (input.CanCache && input.CacheKey != null && ResponseCacheUtilities.ShouldCache(input.Context, _cacheOptions))
        {
            await _responseCache.SetAsync(input.CacheKey, cachedResponse, input.CacheTtl, cancellationToken);
        }

        return ResponseCacheUtilities.CreateResultFromCachedResponse(input.Context, cachedResponse, _etagService);
    }

    private sealed class SingleItemTextFormat
    {
        public required GeoJsonFeature Feature { get; init; }
        public required string OutputFormat { get; init; }
        public required CrsDefinition CrsDefinition { get; init; }
        public required MetadataV2Object CallerResource { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required OgcExposedFieldMapping ExposedFields { get; init; }
    }

    private static IResult FormatSingleItemTextResult(SingleItemTextFormat format)
    {
        if (string.Equals(format.OutputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase))
        {
            var gml = OgcResponseFormatter.BuildGmlSingleFeature(
                format.Feature, format.CrsDefinition.Uri, format.CrsDefinition.AxisOrder);
            return Results.Text(gml, MediaTypes.Gml);
        }

        var fieldNames = ResolveExposedCsvFieldNames(format.CallerResource, null, format.ExposedFields);
        var csv = OgcResponseFormatter.BuildCsvResponse(
            [format.Feature], fieldNames, format.Resource.FindPrimaryIdField()?.Name);
        return Results.Text(csv, MediaTypes.Csv);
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

            var exposedName = exposedFields.ExposedNameOf(field);
            if (projectedProperties is null ||
                projectedProperties.Contains(field.Name) ||
                projectedProperties.Contains(exposedName))
            {
                names.Add(exposedName);
            }
        }

        return names.ToArray();
    }
}

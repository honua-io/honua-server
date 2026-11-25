// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;

namespace Honua.Protocols.Ogc.Common;

internal static class OgcGeoJsonFeatureBuilder
{
    internal static GeoJsonFeature Create(
        Feature feature,
        MetadataV2Object resource,
        AxisOrder axisOrder,
        OgcFeaturesGeometryServices geometryServices,
        IReadOnlySet<string>? projectedProperties = null,
        Func<long, object?>? idFactory = null,
        ImmutableArray<Link>? links = null,
        GeoJsonFeatureBaseBuilder.PreparedSchema? schema = null)
    {
        var geometry = geometryServices.ConvertWkbToSimpleGeometry(feature.Geometry, axisOrder);
        return CreateCore(
            GeoJsonFeatureBaseBuilder.Create(
                feature,
                resource,
                new GeoJsonFeatureBuildOptions(
                    ProjectedProperties: projectedProperties,
                    IncludeObjectIdProperty: ShouldIncludePublicIdentifierProperty(resource, schema, projectedProperties),
                    IdFactory: idFactory ?? (_ => OgcFeatureIdentifierResolver.GetPublicId(feature, resource)),
                    Schema: schema)),
            geometry,
            links, ownsProperties: true);
    }

    internal static GeoJsonFeature Create(
        EncodedGeoJsonFeature feature,
        MetadataV2Object resource,
        AxisOrder axisOrder,
        OgcFeaturesGeometryServices geometryServices,
        IReadOnlySet<string>? projectedProperties = null,
        Func<long, object?>? idFactory = null,
        ImmutableArray<Link>? links = null,
        GeoJsonFeatureBaseBuilder.PreparedSchema? schema = null)
    {
        var geometry = geometryServices.ConvertGeoJsonToSimpleGeometry(feature.GeometryGeoJson, axisOrder);
        return CreateCore(
            GeoJsonFeatureBaseBuilder.Create(
                feature,
                resource,
                new GeoJsonFeatureBuildOptions(
                    ProjectedProperties: projectedProperties,
                    IncludeObjectIdProperty: ShouldIncludePublicIdentifierProperty(resource, schema, projectedProperties),
                    IdFactory: idFactory ?? (_ => OgcFeatureIdentifierResolver.GetPublicId(feature, resource)),
                    Schema: schema)),
            geometry,
            links, ownsProperties: true);
    }

    internal static Dictionary<string, object?> CreateProperties(
        Feature feature,
        GeoJsonFeatureBaseBuilder.PreparedSchema schema,
        IReadOnlySet<string>? projectedProperties)
        => GeoJsonFeatureBaseBuilder.CreateProperties(feature, schema,
            new GeoJsonFeatureBuildOptions(
                ProjectedProperties: projectedProperties,
                IncludeObjectIdProperty: ShouldIncludePublicIdentifierProperty(schema.Resource, schema, projectedProperties)));

    internal static GeoJsonFeatureBaseBuilder.PropertyWritePlan PreparePropertyWritePlan(
        GeoJsonFeatureBaseBuilder.PreparedSchema schema,
        IReadOnlySet<string>? projectedProperties)
        => new(schema, new GeoJsonFeatureBuildOptions(
            ProjectedProperties: projectedProperties,
            IncludeObjectIdProperty: ShouldIncludePublicIdentifierProperty(schema.Resource, schema, projectedProperties)));

    private static bool ShouldIncludePublicIdentifierProperty(
        MetadataV2Object resource, GeoJsonFeatureBaseBuilder.PreparedSchema? schema,
        IReadOnlySet<string>? projectedProperties)
    {
        var name = schema?.ObjectIdFieldName ?? resource.FindPrimaryIdField()?.Name ?? "objectid";
        var identifierIsVisible = schema is not null
            ? schema.HiddenPrimaryIdFieldName is null
            : resource.FindPrimaryIdField() is not { Hidden: true };
        return identifierIsVisible && !name.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase) &&
            (projectedProperties is null || projectedProperties.Contains(name));
    }

    internal static FeatureCollection CreateCollection(
        IReadOnlyCollection<GeoJsonFeature> features,
        long? numberMatched,
        ImmutableArray<Link>? links = null)
        => new()
        {
            Features = [.. features],
            NumberMatched = numberMatched,
            NumberReturned = features.Count,
            Links = links,
            TimeStamp = DateTimeOffset.UtcNow
        };

    // Caller transfers the exact array it has materialized for this response.
    internal static FeatureCollection CreateCollectionWithOwnedFeatures(
        GeoJsonFeature[] features,
        long? numberMatched,
        ImmutableArray<Link>? links = null)
        => new()
        {
            Features = features,
            NumberMatched = numberMatched,
            NumberReturned = features.Length,
            Links = links,
            TimeStamp = DateTimeOffset.UtcNow
        };

    internal static GeoJsonFeature Create(
        object? id,
        IReadOnlyDictionary<string, object?> properties,
        SimpleGeoJsonGeometry? geometry = null,
        ImmutableArray<Link>? links = null)
        => CreateCore(
            GeoJsonFeatureBase.Create(id, properties, geometry is not null),
            geometry,
            links);

    // The caller passes a base it has just built, so its properties dictionary is unshared.
    internal static GeoJsonFeature CreateFromBuiltBase(
        GeoJsonFeatureBase featureBase,
        SimpleGeoJsonGeometry? geometry)
        => CreateCore(featureBase, geometry, links: null, ownsProperties: true);

    private static GeoJsonFeature CreateCore(
        GeoJsonFeatureBase featureBase,
        SimpleGeoJsonGeometry? geometry,
        ImmutableArray<Link>? links,
        bool ownsProperties = false)
        => ownsProperties && featureBase.Properties is Dictionary<string, object?> properties
            ? featureBase.ToOgcGeoJsonFeatureWithOwnedProperties(properties, geometry, links)
            : featureBase.ToOgcGeoJsonFeature(geometry, links);
}

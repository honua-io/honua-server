// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private sealed class WfsGeoJsonShape
    {
        public required MetadataV2Object Resource { get; init; }
        public required GeoJsonFeatureBuildOptions BuildOptions { get; init; }
        public ImmutableHashSet<string>? ProjectedProperties { get; init; }

        // Null when the publication renames no field and declares no computed field.
        public OgcExposedFieldMapping? ExposedFields { get; init; }
    }

    private static WfsGeoJsonShape CreateGeoJsonShape(
        WfsFeatureTypeDescriptor descriptor,
        ImmutableArray<string>? requestedOutFields)
    {
        var resource = descriptor.Resource;
        var idPrefix = descriptor.FeatureIdPrefix;
        var projectedProperties = GetProjectedProperties(requestedOutFields);
        var exposedFields = OgcExposedFieldMapping.For(resource, descriptor.Publication.FieldAliases);
        return new WfsGeoJsonShape
        {
            Resource = resource,
            BuildOptions = GeoJsonFeatureBaseBuilder.PrepareOptions(resource,
                new GeoJsonFeatureBuildOptions(
                    ProjectedProperties: projectedProperties,
                    IncludeObjectIdProperty: ShouldIncludePublicIdentifierProperty(resource),
                    IdFactory: featureId => BuildFeatureId(idPrefix, featureId))),
            ProjectedProperties = projectedProperties,
            ExposedFields = exposedFields.HasAliasesOrComputed ? exposedFields : null,
        };
    }

    // GeoJSON positions are always longitude,latitude (RFC 7946 §3.1.1); OutputAxisOrder applies only to GML.
    private GeoJsonFeature CreateGeoJsonFeature(EncodedGeoJsonFeature feature, WfsGeoJsonShape shape)
    {
        var geometry = _geometryServices.ConvertGeoJsonToSimpleGeometry(feature.GeometryGeoJson, AxisOrder.EastNorth);
        var built = OgcGeoJsonFeatureBuilder.CreateFromBuiltBase(
            GeoJsonFeatureBaseBuilder.Create(feature, shape.Resource, shape.BuildOptions),
            geometry);
        return ExposeGeoJsonFields(built, feature.Attributes, shape);
    }

    private GeoJsonFeature CreateGeoJsonFeature(Feature feature, WfsGeoJsonShape shape)
    {
        var geometry = _geometryServices.ConvertWkbToSimpleGeometry(feature.Geometry, AxisOrder.EastNorth);
        var built = OgcGeoJsonFeatureBuilder.CreateFromBuiltBase(
            GeoJsonFeatureBaseBuilder.Create(feature, shape.Resource, shape.BuildOptions),
            geometry);
        return ExposeGeoJsonFields(built, feature.Attributes, shape);
    }

    private static GeoJsonFeature ExposeGeoJsonFields(
        GeoJsonFeature feature,
        IReadOnlyDictionary<string, object?> physicalAttributes,
        WfsGeoJsonShape shape)
        => shape.ExposedFields is { } exposedFields
            ? exposedFields.ApplyTo(feature, physicalAttributes, shape.ProjectedProperties)
            : feature;
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Protocols.Ogc.Common;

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

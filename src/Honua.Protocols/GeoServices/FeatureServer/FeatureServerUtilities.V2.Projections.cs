// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    internal enum GeoServicesSrsKind
    {
        Unknown,
        Geographic,
        Projected
    }

    internal readonly record struct GeoServicesSrsUnitHint
    {
        public GeoServicesSrsKind Kind { get; init; }
        public double? LinearUnitFactor { get; init; }
    }

    internal sealed record LayerMetadataProjectionOptions
    {
        public bool ReturnDomainNames { get; init; }
        public bool SupportsTopFeaturesQuery { get; init; } = true;
    }

    private static readonly (double Meters, double Tolerance, string UnitName)[] GeoServicesLinearUnits =
    [
        (1.0, 1e-4, "esriMeters"),
        (CrsLinearUnitFactor.InternationalFootMeters, 1e-4, "esriFeet"),
        (CrsLinearUnitFactor.UsSurveyFootMeters, 1e-4, "esriFeet"),
        (1000.0, 1e-2, "esriKilometers"),
        (1609.344, 1e-2, "esriMiles"),
        (1852.0, 1e-2, "esriNauticalMiles"),
        (0.9144, 1e-4, "esriYards"),
        (0.1, 1e-4, "esriDecimeters"),
        (0.01, 1e-5, "esriCentimeters"),
        (0.001, 1e-6, "esriMillimeters"),
        (0.0254, 1e-5, "esriInches")
    ];

    internal static string ResolveGeoServicesSpatialReferenceUnits(
        int srid,
        GeoServicesSrsUnitHint hint = default)
    {
        var isGeographic = hint.Kind switch
        {
            GeoServicesSrsKind.Geographic => true,
            GeoServicesSrsKind.Projected => false,
            _ => SpatialReference.Create(srid).IsGeographic
        };
        if (isGeographic)
        {
            return "esriDecimalDegrees";
        }

        var factor = hint.LinearUnitFactor ?? CrsLinearUnitFactor.LinearUnitToMeters(srid);
        if (!double.IsFinite(factor) || factor <= 0)
        {
            return "esriUnknownUnits";
        }

        foreach (var (meters, tolerance, unitName) in GeoServicesLinearUnits)
        {
            if (Math.Abs(factor - meters) < tolerance)
            {
                return unitName;
            }
        }

        return "esriUnknownUnits";
    }

    internal static LayerResponse ApplyLayerMetadataProjections(
        LayerResponse response,
        LayerMetadataProjectionOptions options)
    {
        var updated = response;
        if (!options.SupportsTopFeaturesQuery && updated.AdvancedQueryCapabilities is not null)
        {
            updated = updated with
            {
                AdvancedQueryCapabilities = updated.AdvancedQueryCapabilities with { SupportsTopFeaturesQuery = false }
            };
        }

        if (!options.ReturnDomainNames)
        {
            return updated;
        }

        var fields = updated.Fields.Select(static f => f.Domain is null
            ? f
            : f with { Domain = new GeoServicesFieldDomainInfo { Type = f.Domain.Type, Name = f.Domain.Name } }).ToArray();
        var subtypes = updated.Subtypes?.Select(static s => s.Domains is null
            ? s
            : s with
            {
                Domains = s.Domains.ToDictionary(
                    static kvp => kvp.Key,
                    static kvp => new GeoServicesFieldDomainInfo { Type = kvp.Value.Type, Name = kvp.Value.Name },
                    StringComparer.OrdinalIgnoreCase)
            }).ToArray();
        return updated with { Fields = fields, Subtypes = subtypes };
    }

    internal static IReadOnlyList<(MetadataV2Field Field, MetadataV2FieldDomain Domain)> CollectVisibleFieldDomains(
        MetadataV2Object schemaResource)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visibleFieldsByName = schemaResource.SchemaFields
            .Where(static field => !field.Hidden)
            .ToDictionary(static field => field.Name, StringComparer.OrdinalIgnoreCase);
        var result = new List<(MetadataV2Field Field, MetadataV2FieldDomain Domain)>();

        foreach (var field in schemaResource.SchemaFields.Where(static field => !field.Hidden && field.Domain is not null))
        {
            if (seen.Add($"{field.Domain!.Name}|{field.Name}"))
            {
                result.Add((field, field.Domain!));
            }
        }

        if (ResolveVisibleSubtypes(schemaResource) is not { } subtypes)
        {
            return result;
        }

        foreach (var subtype in subtypes.Subtypes)
        {
            foreach (var (fieldName, fieldOverride) in subtype.FieldOverrides)
            {
                if (fieldOverride.Domain is { } subtypeDomain &&
                    visibleFieldsByName.TryGetValue(fieldName, out var field) &&
                    seen.Add($"{subtypeDomain.Name}|{field.Name}"))
                {
                    result.Add((field, subtypeDomain));
                }
            }
        }

        return result;
    }

    private static GeoServicesFieldInfo[] MapVisibleFieldsV2(
        MetadataV2Object resource,
        string objectIdFieldName,
        string? globalIdFieldName)
    {
        var tracked = resource.Editing is not null
            ? new HashSet<string>(EditorTrackingFields.Names(resource.Editing), StringComparer.OrdinalIgnoreCase)
            : null;
        return
        [
            .. ResolveVisibleFieldsV2(resource).Select(field =>
            {
                var mapped = MapFieldInfoV2(field, objectIdFieldName, globalIdFieldName);
                return tracked is not null && tracked.Contains(field.Name)
                    ? mapped with { Editable = false }
                    : mapped;
            })
        ];
    }
}

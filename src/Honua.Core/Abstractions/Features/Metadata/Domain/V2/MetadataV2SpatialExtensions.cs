// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Metadata.Domain.V2;

public static class MetadataV2SpatialExtensions
{
    public static int? ReadSrid(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.Spatial?.SpatialReference?.ResolveSrid();
    }

    // A service that declares no spatial reference uses that of its first resource which has one.
    public static int ResolveSrid(this MetadataV2Service? service, params IEnumerable<MetadataV2Object> resources)
        => service?.SpatialReference?.ResolveSrid()
            ?? resources.Select(ReadSrid).FirstOrDefault(static srid => srid.HasValue)
            ?? SpatialReference.WGS84.Wkid;

    // The SRID of the stored geometry column, which predicates compare against.
    public static int? ReadStorageSrid(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.Spatial?.StorageCrs?.ResolveSrid() ?? resource.ReadSrid();
    }

    public static MetadataV2Bbox? ReadBbox(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.Spatial?.Bbox;
    }

    public static MetadataV2GeometryType ReadGeometryType(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None;
    }

    public static bool HasGeometry(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.ReadGeometryType() != MetadataV2GeometryType.None
            || resource.FindPrimaryGeometryField() is not null;
    }

    // A geography column's edges are geodesics on the ellipsoid, not straight lines in the plane.
    public static bool HasGeodesicGeometry(this MetadataV2Object resource)
        => resource.FindPrimaryGeometryField()?.Type == MetadataV2FieldType.Geography;

    public static bool MayLackGeometry(this MetadataV2Object resource)
        => resource.FindPrimaryGeometryField() is not { Nullable: false };

    public static MetadataV2Field? FindPrimaryGeometryField(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var explicitName = resource.Spatial?.PrimaryGeometryField;
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            foreach (var field in resource.SchemaFields.Where(field => string.Equals(field.Name, explicitName, StringComparison.OrdinalIgnoreCase)))
            {
                return field;
            }
        }

        foreach (var field in resource.SchemaFields)
        {
            for (var i = 0; i < field.SemanticRoles.Count; i++)
            {
                if (string.Equals(field.SemanticRoles[i], "geometry.primary", StringComparison.OrdinalIgnoreCase))
                {
                    return field;
                }
            }
        }

        foreach (var field in resource.SchemaFields.Where(field => field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
        {
            return field;
        }

        return null;
    }

    public static MetadataV2TemporalFields ReadTemporalFields(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var t = resource.Temporal;
        if (t is null)
        {
            return new MetadataV2TemporalFields(null, null, null);
        }
        return new MetadataV2TemporalFields(t.StartTimeField, t.EndTimeField, t.TrackIdField);
    }

    public static MetadataV2Field? FindPrimaryIdField(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        foreach (var field in resource.SchemaFields)
        {
            for (var i = 0; i < field.SemanticRoles.Count; i++)
            {
                if (string.Equals(field.SemanticRoles[i], "id.primary", StringComparison.OrdinalIgnoreCase))
                {
                    return field;
                }
            }
        }
        foreach (var field in resource.SchemaFields.Where(field =>
            string.Equals(field.Name, "objectid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(field.Name, "id", StringComparison.OrdinalIgnoreCase)))
        {
            return field;
        }
        return null;
    }

    // Only a declared primary id counts: legacy metadata without roles may name a source attribute id or objectid.
    public static MetadataV2Field? FindDeclaredIntegerPrimaryIdField(this MetadataV2Object resource)
        => resource.FindPrimaryIdField() is { } field && field.IsDeclaredIntegerPrimaryId() ? field : null;

    public static bool IsDeclaredIntegerPrimaryId(this MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger
           && field.SemanticRoles.Contains("id.primary", StringComparer.OrdinalIgnoreCase);
}

public readonly record struct MetadataV2TemporalFields(string? StartTimeField, string? EndTimeField, string? TrackIdField);

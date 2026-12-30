// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

internal sealed partial class StreamingGeoJsonReader
{
    private const int MaxQuotedTypeLength = 40;

    // The geometry the feature stores, or the error that keeps the feature out of the import.
    // NullGeometry is set for an RFC 7946 unlocated feature, which is imported without geometry.
    private readonly record struct FeatureCheck(NtsGeometry? Geometry, ImportValidationIssue? Error)
    {
        public ImportValidationIssue? NullGeometry { get; init; }
    }

    private List<ImportValidationIssue> ValidateFeature(JsonElement root, int featureIndex)
    {
        var check = CheckFeature(root, featureIndex);
        if (check.Error is { } error)
        {
            return [error];
        }

        if (check.NullGeometry is { } nullGeometry)
        {
            return [nullGeometry];
        }

        return TopologyIssue(check.Geometry!, featureIndex) is { } topology ? [topology] : [];
    }

    private FeatureCheck CheckFeature(JsonElement root, int? featureIndex)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out var typeElement) ||
            typeElement.ValueKind != JsonValueKind.String ||
            !typeElement.ValueEquals("Feature"))
        {
            return Rejected(ImportValidationIssue.Create(ImportValidationErrorCodes.InvalidGeoJson, "GeoJSON features must have type \"Feature\".", featureIndex, "type"));
        }

        if (!root.TryGetProperty("geometry", out var geometryElement))
        {
            return Rejected(ImportValidationIssue.Create(ImportValidationErrorCodes.GeometryMissing, "GeoJSON feature is missing geometry.", featureIndex, "geometry"));
        }

        if (geometryElement.ValueKind == JsonValueKind.Null)
        {
            return new FeatureCheck(null, null)
            {
                NullGeometry = ImportValidationIssue.Create(
                    ImportValidationErrorCodes.GeometryMissing,
                    "GeoJSON feature has a null geometry; it was imported without geometry.",
                    featureIndex,
                    "geometry",
                    ImportValidationSeverity.Warning)
            };
        }

        return CheckGeometry(geometryElement, featureIndex);
    }

    private FeatureCheck CheckGeometry(JsonElement geometryElement, int? featureIndex)
    {
        if (geometryElement.ValueKind != JsonValueKind.Object)
        {
            return Rejected(ImportValidationIssue.Create(ImportValidationErrorCodes.GeometryInvalid, "GeoJSON feature geometry must be an object.", featureIndex, "geometry"));
        }

        if (!geometryElement.TryGetProperty("type", out var geometryTypeElement) ||
            geometryTypeElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(geometryTypeElement.GetString()))
        {
            return Rejected(ImportValidationIssue.Create(ImportValidationErrorCodes.GeometryMissing, "GeoJSON feature geometry is missing a type.", featureIndex, "geometry.type"));
        }

        var geometryType = geometryTypeElement.GetString()!;
        if (!_knownGeometryTypes.Contains(geometryType))
        {
            return Rejected(ImportValidationIssue.Create(ImportValidationErrorCodes.GeometryUnknownType,
                $"GeoJSON geometry type \"{ImportMessageText.Excerpt(geometryType, MaxQuotedTypeLength)}\" is not supported.", featureIndex, "geometry.type"));
        }

        var geometry = HasCompleteGeometryComponents(geometryElement) ? ParseGeometry(geometryElement) : null;
        if (geometry is null)
        {
            return Rejected(ImportValidationIssue.Create(ImportValidationErrorCodes.GeometryInvalid, "GeoJSON geometry coordinates are invalid or incomplete.", featureIndex, "geometry"));
        }

        return ValidateParsedGeometry(geometry) is { } validationError
            ? Rejected(ImportValidationIssue.Create(ImportValidationErrorCodes.GeometryInvalid, validationError, featureIndex, "geometry"))
            : new FeatureCheck(geometry, null);
    }

    private static FeatureCheck Rejected(ImportValidationIssue error) => new(null, error);

    // Topology validity (self-intersection, ring orientation, hole placement) is a row-level warning, not a file
    // failure: the per-row validity gate at insertion repairs (default) or rejects invalid geometry per
    // ImportLimits.GeometryValidityMode. Only areal geometry can be topologically invalid, and Accept mode stores
    // geometry as-is, so nothing is flagged there.
    private ImportValidationIssue? TopologyIssue(NtsGeometry geometry, int featureIndex)
    {
        if (_limits.GeometryValidityMode == Honua.Core.Configuration.ValidationMode.Accept
            || geometry.OgcGeometryType is not (NetTopologySuite.Geometries.OgcGeometryType.Polygon
                or NetTopologySuite.Geometries.OgcGeometryType.MultiPolygon
                or NetTopologySuite.Geometries.OgcGeometryType.GeometryCollection)
            || AsStored(geometry).IsValid)
        {
            return null;
        }

        var action = _limits.GeometryValidityMode == Honua.Core.Configuration.ValidationMode.Strict ? "rejected" : "repaired";
        return ImportValidationIssue.Create(
            ImportValidationErrorCodes.GeometryInvalidRepairable,
            $"Geometry is topologically invalid and will be {action} on import (mode={_limits.GeometryValidityMode}).",
            featureIndex,
            "geometry",
            ImportValidationSeverity.Warning);
    }

    // The factory labels every geometry as WGS 84, also in a file that declares a projected system.
    private static NtsGeometry AsStored(NtsGeometry geometry)
        => geometry.EnvelopeInternal is { MinX: >= -180, MaxX: <= 180 }
            ? AntimeridianCutter.UnwrapStoredGeometry(geometry, geometry.SRID) is { IsValid: false } invalid
                ? invalid
                : AntimeridianCutter.TryCutStoredGeometry(geometry, geometry.SRID)
            : geometry;
}

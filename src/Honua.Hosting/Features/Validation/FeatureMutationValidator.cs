// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Core.Geometries;

namespace Honua.Infrastructure.Validation;

internal sealed class FeatureMutationValidator
{
    private readonly IGeometryValidator _geometryValidator;

    public FeatureMutationValidator(IGeometryValidator geometryValidator)
    {
        _geometryValidator = geometryValidator ?? throw new ArgumentNullException(nameof(geometryValidator));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Kept as an instance method for the validator service API.")]
    public ValidationResult<ImmutableDictionary<string, object?>> ValidateAttributes(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?>? attributes,
        ValidationExtensions.AttributeValidationMode mode,
        bool isUpdate = false)
    {
        return isUpdate
            ? resource.ValidateUpdateAttributesV2(attributes, mode)
            : resource.ValidateAttributesV2(attributes, mode);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Kept as an instance method for the validator service API.")]
    public ValidationResult<ImmutableDictionary<string, object?>> ValidateUpdate(
        MetadataV2Object resource,
        AttributeUpdate update,
        ValidationExtensions.AttributeValidationMode mode)
        => resource.ValidateUpdateV2(update, mode);

    public Task<GeometryMutationResult> ValidateGeometryAsync(
        MetadataV2Object resource,
        byte[]? geometry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return ValidateGeometryAsync(
            geometry,
            ResolveLayerGeometryType(resource),
            resource.ReadSrid(),
            cancellationToken);
    }

    // None does not constrain the submitted geometry's shape.
    public Task<GeometryMutationResult> ValidateGeometryAsync(
        byte[]? geometry,
        MetadataV2GeometryType layerGeometryType,
        CancellationToken cancellationToken)
        => ValidateGeometryAsync(geometry, layerGeometryType, layerSrid: null, cancellationToken);

    private async Task<GeometryMutationResult> ValidateGeometryAsync(
        byte[]? geometry,
        MetadataV2GeometryType layerGeometryType,
        int? layerSrid,
        CancellationToken cancellationToken)
    {
        if (geometry == null || geometry.Length == 0)
        {
            return GeometryMutationResult.Success(geometry);
        }

        var finalGeometry = RingClosure.CloseWkbRings(geometry);
        if (layerSrid is int srid && FindLongitudeError(finalGeometry, srid) is { } longitudeError)
        {
            return GeometryMutationResult.Failure(longitudeError);
        }

        var validationResult = await _geometryValidator.ValidateCompleteAsync(finalGeometry, cancellationToken);
        if (!validationResult.IsValid)
        {
            return GeometryMutationResult.Failure(FormatErrors(validationResult));
        }

        return GeometryTypeEnforcement.Enforce(finalGeometry, layerGeometryType);
    }

    private string? FindLongitudeError(byte[] wkb, int srid)
    {
        if (!LongitudeSpanValidator.AppliesTo(srid))
        {
            return null;
        }

        // Structure, finiteness and size limits come first: the longitude checks parse the whole shape.
        if (_geometryValidator.ValidateWkb(wkb) is { IsValid: false } structure)
        {
            return FormatErrors(structure);
        }

        // Only known degree-based SRIDs have degree bounds, so grad-based systems such as EPSG:4807 are not misjudged.
        var boundsError = GeographicSridClassifier.IsGeographicSrid(srid) ? GeographicBoundsValidator.Validate(wkb, srid) : null;
        if (boundsError is not null || GeometryTypeEnforcement.TryReadWkb(wkb) is not { } geometry)
        {
            return boundsError;
        }

        return LongitudeSpanValidator.Validate(geometry, srid);
    }

    private static string FormatErrors(GeometryValidationResult validationResult)
        => string.Join("; ", validationResult.Errors.Select(static error => error.Message));

    public static MetadataV2GeometryType ResolveLayerGeometryType(MetadataV2Object resource)
        => resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None;
}

internal static class GeometryTypeEnforcement
{
    public static GeometryMutationResult Enforce(byte[]? finalGeometry, MetadataV2GeometryType layerGeometryType)
    {
        var expectedFamily = GetLayerFamily(layerGeometryType);
        if (expectedFamily is null || finalGeometry is null || finalGeometry.Length == 0)
        {
            return GeometryMutationResult.Success(finalGeometry);
        }

        if (TryReadWkb(finalGeometry) is not { } parsed)
        {
            return GeometryMutationResult.Failure("Geometry could not be read to verify the layer geometry type.");
        }

        var actualFamily = GetFamily(parsed.OgcGeometryType);
        if (actualFamily == expectedFamily)
        {
            var promoted = (layerGeometryType, parsed) switch
            {
                (MetadataV2GeometryType.MultiPoint, NetTopologySuite.Geometries.Point point)
                    => (NetTopologySuite.Geometries.Geometry)parsed.Factory.CreateMultiPoint([point]),
                (MetadataV2GeometryType.MultiLineString, NetTopologySuite.Geometries.LineString line)
                    => parsed.Factory.CreateMultiLineString([line]),
                (MetadataV2GeometryType.MultiPolygon, NetTopologySuite.Geometries.Polygon polygon)
                    => parsed.Factory.CreateMultiPolygon([polygon]),
                _ => null
            };
            if (promoted is null)
            {
                return GeometryMutationResult.Success(finalGeometry);
            }

            promoted.SRID = parsed.SRID;
            return GeometryMutationResult.Success(WriteWkb(promoted, finalGeometry));
        }

        return GeometryMutationResult.Failure(
            $"Geometry type {parsed.GeometryType} does not match the layer geometry type {layerGeometryType}.");
    }

    private enum GeometryFamily
    {
        Point = 0,
        Line = 1,
        Polygon = 2
    }

    private static GeometryFamily? GetLayerFamily(MetadataV2GeometryType layerGeometryType)
        => layerGeometryType switch
        {
            MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint => GeometryFamily.Point,
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString => GeometryFamily.Line,
            MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon => GeometryFamily.Polygon,
            // None / Mixed / GeometryCollection layers do not constrain the geometry shape.
            _ => null
        };

    private static GeometryFamily? GetFamily(NetTopologySuite.Geometries.OgcGeometryType type)
        => type switch
        {
            NetTopologySuite.Geometries.OgcGeometryType.Point or NetTopologySuite.Geometries.OgcGeometryType.MultiPoint
                => GeometryFamily.Point,
            NetTopologySuite.Geometries.OgcGeometryType.LineString or NetTopologySuite.Geometries.OgcGeometryType.MultiLineString
                => GeometryFamily.Line,
            NetTopologySuite.Geometries.OgcGeometryType.Polygon or NetTopologySuite.Geometries.OgcGeometryType.MultiPolygon
                => GeometryFamily.Polygon,
            _ => null
        };

    internal static NetTopologySuite.Geometries.Geometry? TryReadWkb(byte[] wkb)
    {
        try
        {
            return new NetTopologySuite.IO.WKBReader().Read(wkb);
        }
        catch (Exception ex) when (ex is ArgumentException or NetTopologySuite.IO.ParseException
            or IOException or InvalidOperationException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    internal static byte[] WriteWkb(NetTopologySuite.Geometries.Geometry geometry, byte[]? source = null)
    {
        // Empty geometries have no coordinates from which to infer dimensions.
        // Preserve the source WKB's EWKB flags or ISO dimensional type offset.
        var type = source is { Length: >= 5 }
            ? source[0] == 1
                ? BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(1, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(1, 4))
            : 0u;
        var dimension = (type & 0x1fffffffu) / 1000;
        var emitZ = (type & 0x80000000u) != 0 || dimension is 1 or 3;
        var emitM = (type & 0x40000000u) != 0 || dimension is 2 or 3;
        foreach (var coordinate in geometry.Coordinates)
        {
            emitZ |= !double.IsNaN(coordinate.Z);
            emitM |= !double.IsNaN(coordinate.M);
        }

        var writer = new GeometryWkbWriter { EmbedsSrid = geometry.SRID > 0, WritesZ = emitZ, WritesM = emitM };
        return writer.Write(geometry);
    }
}

internal sealed record GeometryMutationResult
{
    public bool IsValid { get; init; }
    public byte[]? Geometry { get; init; }
    public string? ErrorMessage { get; init; }

    public static GeometryMutationResult Success(byte[]? geometry)
        => new() { IsValid = true, Geometry = geometry };

    public static GeometryMutationResult Failure(string errorMessage)
        => new() { IsValid = false, ErrorMessage = errorMessage };
}

internal static class MetadataV2AttributeValidation
{
    public static ValidationResult<ImmutableDictionary<string, object?>> ValidateAttributesV2(
        this MetadataV2Object resource,
        IReadOnlyDictionary<string, object?>? attributes,
        ValidationExtensions.AttributeValidationMode mode = ValidationExtensions.AttributeValidationMode.Strict)
        => FeatureAttributeValidator.Validate(
            resource,
            attributes,
            CreateOptions(mode, AttributeMutationOperation.Insert));

    public static ValidationResult<ImmutableDictionary<string, object?>> ValidateUpdateAttributesV2(
        this MetadataV2Object resource,
        IReadOnlyDictionary<string, object?>? attributes,
        ValidationExtensions.AttributeValidationMode mode = ValidationExtensions.AttributeValidationMode.Strict)
        => FeatureAttributeValidator.Validate(
            resource,
            attributes,
            CreateOptions(mode, AttributeMutationOperation.Update));

    public static ValidationResult<ImmutableDictionary<string, object?>> ValidateUpdateV2(
        this MetadataV2Object resource,
        AttributeUpdate update,
        ValidationExtensions.AttributeValidationMode mode)
        => FeatureAttributeValidator.Validate(
            resource,
            update.Submitted,
            CreateOptions(mode, AttributeMutationOperation.Update) with
            {
                SubtypeDomainFields = SubtypeDomainValidator.FieldsWithSubtypeDomain(resource, update),
            });

    private static AttributeValidationOptions CreateOptions(
        ValidationExtensions.AttributeValidationMode mode,
        AttributeMutationOperation operation)
        => new(
            mode == ValidationExtensions.AttributeValidationMode.GeoServices
                ? AttributeValidationProfile.GeoServices : AttributeValidationProfile.Strict,
            operation,
            // JSON and GeoServices clients have no exact wire type. gRPC stays strict.
            mode == ValidationExtensions.AttributeValidationMode.Strict
                ? ExactValueCoercion.None
                : ExactValueCoercion.CanonicalText);
}

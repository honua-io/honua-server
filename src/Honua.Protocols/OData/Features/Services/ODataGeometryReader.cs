// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed class ODataGeometryReader(
    ICrsRegistry crsRegistry,
    IGeometryService geometryService,
    FeatureMutationValidator mutationValidator)
{
    public async Task<GeometryProcessingResult> ReadAsync(
        ODataSpatialGeometry? geometry,
        (MetadataV2Object Resource, int Srid) layer,
        CancellationToken cancellationToken)
    {
        var crsResolution = await ODataCrsUtilities.TryResolveGeometryCrsAsync(crsRegistry, geometry, layer.Srid, cancellationToken)
            .ConfigureAwait(false);
        if (!crsResolution.IsValid)
        {
            return GeometryProcessingResult.Invalid(crsResolution.ErrorMessage ?? "Unsupported geometry CRS.");
        }

        var conversion = ODataGeometryConverter.ConvertGeometryToWkb(geometryService, geometry, layer.Srid, crsResolution.Definition);
        if (!conversion.IsSuccess)
        {
            return GeometryProcessingResult.Invalid(conversion.ErrorMessage ?? "Invalid geometry.");
        }

        var validation = await mutationValidator.ValidateGeometryAsync(layer.Resource, conversion.Wkb, cancellationToken).ConfigureAwait(false);
        return validation.IsValid
            ? GeometryProcessingResult.Valid(validation.Geometry)
            : GeometryProcessingResult.Invalid($"Invalid geometry: {validation.ErrorMessage}");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerQueryHandler
{
    private static bool HasUnknownRequestedFields(MetadataV2Object resource, string? outFields)
        => !string.IsNullOrWhiteSpace(outFields) &&
           outFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Any(field => !resource.SchemaFields.Any(schemaField =>
                   schemaField.Name.Equals(field, StringComparison.OrdinalIgnoreCase)));

    private static (QuantizationTransform? Transform, IResult? Error) ResolveQueryQuantization(
        HttpContext context,
        string? rawQuantization,
        double? maxAllowableOffset)
    {
        if (rawQuantization is null)
        {
            return (null, null);
        }

        var quantization = FeatureQuantizer.Parse(rawQuantization, maxAllowableOffset);
        return quantization.Error is not null
            ? (null, StandardErrorHelpers.CreateBadRequest(context, quantization.Error))
            : (quantization.Transform, null);
    }
}

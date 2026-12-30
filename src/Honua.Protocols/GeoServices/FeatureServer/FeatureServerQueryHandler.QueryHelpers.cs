// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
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

    private static QuantizationTransform? ResolveRequiredQueryQuantization(
        string? rawQuantization,
        double? maxAllowableOffset)
    {
        if (rawQuantization is null)
        {
            return null;
        }

        var quantization = FeatureQuantizer.Parse(rawQuantization, maxAllowableOffset);
        if (quantization.Error is not null)
        {
            throw new ArgumentException(quantization.Error);
        }

        return quantization.Transform;
    }

    private static ImmutableDictionary<string, MetadataV2FieldType>? ResolveGroupByFieldTypes(
        MetadataV2Object resource,
        ImmutableArray<string>? groupByFields)
    {
        if (groupByFields is not { IsDefaultOrEmpty: false })
        {
            return null;
        }

        var builder = ImmutableDictionary.CreateBuilder<string, MetadataV2FieldType>(StringComparer.OrdinalIgnoreCase);
        foreach (var groupField in groupByFields.Value)
        {
            var schemaField = resource.SchemaFields.FirstOrDefault(
                field => field.Name.Equals(groupField, StringComparison.OrdinalIgnoreCase));
            if (schemaField is not null)
            {
                builder[groupField] = schemaField.Type;
            }
        }

        return builder.Count == 0 ? null : builder.ToImmutable();
    }
}

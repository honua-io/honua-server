// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Stac;

// STAC serves JSON only, so an f value that does not ask for JSON is refused rather than ignored.
internal static class StacQueryValidation
{
    private static readonly HashSet<string> _jsonFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "geojson", "application/json", "application/geo+json"
    };

    internal static IResult? Validate(HttpContext context, IReadOnlySet<string> allowedParameters)
    {
        var parameterError = OgcCommonUtilities.ValidateQueryParameters(context.Request, allowedParameters);
        if (parameterError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, parameterError.Value ?? "Invalid query parameters.");
        }

        var format = context.Request.Query["f"].ToString();
        return string.IsNullOrEmpty(format) || _jsonFormats.Contains(format)
            ? null
            : StandardErrorHelpers.CreateBadRequest(
                context, $"Unsupported format '{format}'. Supported formats: json, geojson.");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Rendering;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Rendering;

// Reads the render parameters every raster tile route shares, and reports a refused one in the caller's error format.
internal static class RasterRenderHttp
{
    // Tile routes take their image format from the path or their own parameter, not from the render spec.
    private const string FormatParameter = "format";

    internal static RasterRenderSpecBindResult BindQuery(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = query
            .Where(static pair => !string.Equals(pair.Key, FormatParameter, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(
                static pair => pair.Key,
                static pair => (IReadOnlyList<string>)pair.Value.Select(static value => value ?? string.Empty).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var bound = RasterRenderSpecQueryBinder.TryBind(parameters);
        return bound.Spec is { } spec && RasterRenderRules.Validate(spec) is { } error
            ? RasterRenderSpecBindResult.FromError(error)
            : bound;
    }

    internal static IResult CreateBadRequest(HttpContext context, RasterRenderError error)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(error);
        return StandardErrorResponseFormatter.FormatError(
            context,
            StandardErrorResponse.BadRequest(error.Message, DescribeLocation(error)),
            new ErrorResponseFormatterOptions
            {
                GeoServicesUseHttpStatus = true,
                MachineCode = error.Code,
                Position = error.Position,
                JsonPointer = error.JsonPointer,
                Parameters = error.Parameters,
            });
    }

    private static string[]? DescribeLocation(RasterRenderError error)
    {
        if (error.JsonPointer is { Length: > 0 } pointer)
        {
            return [$"JSON pointer: '{pointer}'"];
        }

        return error.Position is { } position
            ? [string.Create(CultureInfo.InvariantCulture, $"Position: {position}")]
            : null;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;

namespace Honua.Infrastructure.Validation;

public static class ValidationErrorHelpers
{
    public static async Task WriteAdminMethodNotAllowedAsync(
        HttpContext context,
        ISet<string> allowedMethods,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(allowedMethods);

        var allowHeader = string.Join(", ", allowedMethods);
        var problemDetails = ProblemDetailsHelpers.CreateAdminProblemDetails(
            context,
            StatusCodes.Status405MethodNotAllowed,
            $"Allowed methods: {allowHeader}");

        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        context.Response.ContentType = ProblemDetailsHelpers.ContentType;
        context.Response.Headers["Allow"] = allowHeader;

        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            problemDetails,
            ProblemJsonContext.Default.ProblemDetailsResponse,
            cancellationToken);
    }

    public static IResult CreateUnsupportedMediaType(HttpContext context, string receivedType, ISet<string> allowedTypes)
    {
        var message = $"Unsupported media type '{receivedType}'. Supported types: {string.Join(", ", allowedTypes)}";
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status415UnsupportedMediaType,
            "Unsupported Media Type",
            message);

        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }
}

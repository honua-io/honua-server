// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;

namespace Honua.Protocols.Ogc.Classic.Wfs20;

internal static class Wfs20ErrorResults
{
    internal static IResult CreateBadRequest(
        HttpContext context,
        string exceptionCode,
        string detail,
        string? locator = null,
        IReadOnlyList<string>? additionalDetails = null)
    {
        return Create(
            context,
            StandardErrorResponse.BadRequest(detail, additionalDetails),
            exceptionCode,
            locator);
    }

    internal static IResult CreateConflict(
        HttpContext context,
        string exceptionCode,
        string detail,
        string? locator = null)
    {
        return Create(
            context,
            StandardErrorResponse.Conflict(detail),
            exceptionCode,
            locator);
    }

    internal static IResult CreateNotImplemented(
        HttpContext context,
        string exceptionCode,
        string detail,
        string? locator = null,
        IReadOnlyList<string>? additionalDetails = null)
    {
        return Create(
            context,
            new StandardErrorResponse(
                StatusCodes.Status501NotImplemented,
                "Not Implemented",
                detail,
                additionalDetails),
            exceptionCode,
            locator);
    }

    internal static IResult CreateNotFound(
        HttpContext context,
        string exceptionCode,
        string detail,
        string? locator = null,
        IReadOnlyList<string>? additionalDetails = null)
    {
        return Create(
            context,
            StandardErrorResponse.NotFound(detail, additionalDetails),
            exceptionCode,
            locator);
    }

    internal static IResult CreateForbidden(
        HttpContext context,
        string exceptionCode,
        string detail,
        string? locator = null,
        IReadOnlyList<string>? additionalDetails = null)
    {
        return Create(
            context,
            StandardErrorResponse.Forbidden(detail, additionalDetails),
            exceptionCode,
            locator);
    }

    internal static IResult CreateUnauthorized(
        HttpContext context,
        string exceptionCode,
        string detail,
        string? locator = null,
        IReadOnlyList<string>? additionalDetails = null)
    {
        return Create(
            context,
            StandardErrorResponse.Unauthorized(detail, additionalDetails),
            exceptionCode,
            locator);
    }

    private static IResult Create(
        HttpContext context,
        StandardErrorResponse errorResponse,
        string exceptionCode,
        string? locator)
    {
        return StandardErrorResponseFormatter.FormatError(
            context,
            errorResponse,
            new ErrorResponseFormatterOptions
            {
                WfsExceptionCode = exceptionCode,
                WfsExceptionLocator = locator
            });
    }
}

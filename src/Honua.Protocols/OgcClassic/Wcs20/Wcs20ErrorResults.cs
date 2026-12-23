// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal static class Wcs20ErrorResults
{
    internal static IResult CreateBadRequest(string exceptionCode, string detail, string? locator = null)
        => Create(StatusCodes.Status400BadRequest, exceptionCode, detail, locator);

    internal static IResult CreateNotFound(string exceptionCode, string detail, string? locator = null)
        => Create(StatusCodes.Status404NotFound, exceptionCode, detail, locator);

    internal static IResult CreateForbidden(string detail)
        => Create(StatusCodes.Status403Forbidden, Wcs20Utilities.ExceptionCodes.NoApplicableCode, detail, null);

    internal static IResult CreateUnauthorized(string detail)
        => Create(StatusCodes.Status401Unauthorized, Wcs20Utilities.ExceptionCodes.NoApplicableCode, detail, null);

    internal static IResult CreateNotImplemented(string exceptionCode, string detail, string? locator = null)
        => Create(StatusCodes.Status501NotImplemented, exceptionCode, detail, locator);

    internal static IResult CreateInternalServerError(string detail)
        => Create(StatusCodes.Status500InternalServerError, Wcs20Utilities.ExceptionCodes.NoApplicableCode, detail, null);

    internal static IResult CreateServiceUnavailable(string detail)
        => Create(StatusCodes.Status503ServiceUnavailable, Wcs20Utilities.ExceptionCodes.NoApplicableCode, detail, null);

    internal static IResult CreatePayloadTooLarge(string detail, string? locator = null)
        => Create(StatusCodes.Status413PayloadTooLarge, Wcs20Utilities.ExceptionCodes.NoApplicableCode, detail, locator);

    internal static IResult CreateTooManyRequests(string detail, string? locator = null)
        => Create(StatusCodes.Status429TooManyRequests, Wcs20Utilities.ExceptionCodes.NoApplicableCode, detail, locator);

    private static IResult Create(int statusCode, string exceptionCode, string detail, string? locator)
        => OwsExceptionReport.CreateXmlResult(
            OwsExceptionEnvelope.Ows20WithSchema,
            new OwsExceptionPayload(exceptionCode, detail) { Locator = locator },
            statusCode);
}

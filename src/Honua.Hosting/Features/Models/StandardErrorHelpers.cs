// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Backpressure;
using Honua.Infrastructure.Security;

namespace Honua.Infrastructure.Models;

internal static class StandardErrorHelpers
{
    internal static IResult CreateBadRequest(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.BadRequest(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateUnauthorized(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.Unauthorized(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    // A GeoServices invalid token is HTTP 200 with body code 498, and an OGC request keeps HTTP 401.
    internal static IResult CreateInvalidToken(HttpContext context, string detail = "Invalid token.")
    {
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status401Unauthorized,
            "Invalid Token",
            detail);
        return StandardErrorResponseFormatter.FormatError(
            context,
            errorResponse,
            new ErrorResponseFormatterOptions { GeoServicesBodyCode = GeoServicesErrorCodes.InvalidToken });
    }

    internal static IResult CreateForbidden(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.Forbidden(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreatePaymentRequired(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.PaymentRequired(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateNotFound(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.NotFound(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateConflict(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.Conflict(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreatePreconditionFailed(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.PreconditionFailed(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateInternalServerError(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.InternalServerError(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    // Request-boundary mapping for a failed feature query: a caller error raised below the
    // handler (a field the caller's policy hides, a layer the caller is refused, a filter value
    // the database cannot evaluate), an unsupported provider capability, a retryable outage, or a
    // source schema mismatch keeps its own status; anything else is a generic 500 with the given detail.
    internal static IResult CreateQueryFailure(HttpContext context, Exception exception, string internalErrorDetail)
        => exception switch
        {
            NotSupportedException => CreateNotImplemented(context, "The requested query operation is not supported by this data provider."),
            MaskedFieldReferenceException or ResourceAccessDeniedException => CreateFromException(context, exception),
            _ when ExceptionMapper.IsRetryableServiceUnavailable(exception) => CreateFromException(context, exception),
            _ when ExceptionMapper.IsLayerSourceRefusal(exception) || ExceptionMapper.IsDataException(exception) => CreateFromException(context, exception),
            _ => CreateInternalServerError(context, internalErrorDetail)
        };

    // For a caller that has no log line of its own for the failed query.
    internal static IResult CreateLoggedQueryFailure(HttpContext context, Exception exception, string internalErrorDetail)
    {
        var answer = CreateQueryFailure(context, exception, internalErrorDetail);
        var statusCode = (answer as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status500InternalServerError;
        if (statusCode >= StatusCodes.Status500InternalServerError)
        {
            ServerErrorLog.Record(context, exception, statusCode);
        }

        return answer;
    }

    // A retryable outage, a refused layer, or a layer source refusal keeps its own status and message; anything else is a generic 500.
    internal static IResult CreateReadFailure(HttpContext context, Exception exception, string internalErrorDetail)
        => exception is ResourceAccessDeniedException
            || ExceptionMapper.IsRetryableServiceUnavailable(exception)
            || ExceptionMapper.IsLayerSourceRefusal(exception)
            ? CreateFromException(context, exception)
            : CreateInternalServerError(context, internalErrorDetail);

    internal static IResult CreateWriteFailure(HttpContext context, Exception exception, string internalErrorDetail)
    {
        if (!ExceptionMapper.ExplainsFailedWrite(exception))
        {
            return CreateInternalServerError(context, internalErrorDetail);
        }

        if (!ExceptionMapper.IsTransientDatabaseFailure(exception))
        {
            return CreateFromException(context, exception);
        }

        ServerErrorLog.RecordExceptionTelemetry(context, exception, StatusCodes.Status503ServiceUnavailable);
        return CreateInterruptedWrite(context);
    }

    internal static IResult CreateInterruptedWrite(HttpContext context)
    {
        UnreachableDatabase.MarkInterruptedWrite(context);
        return CreateServiceUnavailable(
            context, ExceptionMapper.InterruptedWriteDetail, ExceptionMapper.DatabaseUnavailableRetryAfterSeconds);
    }

    internal static IResult CreateMethodNotAllowed(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status405MethodNotAllowed,
            "Method Not Allowed",
            detail,
            additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateNotImplemented(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status501NotImplemented,
            "Not Implemented",
            detail,
            additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateNotAcceptable(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status406NotAcceptable,
            "Not Acceptable",
            detail,
            additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateUnsupportedMediaType(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status415UnsupportedMediaType,
            "Unsupported Media Type",
            detail,
            additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreatePayloadTooLarge(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status413PayloadTooLarge,
            "Payload Too Large",
            detail,
            additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateUnprocessableEntity(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status422UnprocessableEntity,
            "Unprocessable Entity",
            detail,
            additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateServiceUnavailable(
        HttpContext context,
        string detail,
        int? retryAfterSeconds = null,
        IReadOnlyList<string>? additionalDetails = null,
        bool retryable = false)
    {
        retryable |= retryAfterSeconds.HasValue;
        var errorResponse = StandardErrorResponse.ServiceUnavailable(detail, retryAfterSeconds, additionalDetails);

        var options = CreateBackpressureOptions(
            context,
            BackpressureMetadata.ServiceUnavailableCode,
            retryAfterSeconds,
            retryable);

        return StandardErrorResponseFormatter.FormatError(context, errorResponse, options);
    }

    internal static IResult CreateRetryableUnavailable(HttpContext context, Exception cause, string detail)
    {
        ServerErrorLog.Record(context, cause, StatusCodes.Status503ServiceUnavailable);
        return CreateServiceUnavailable(context, detail, retryable: true);
    }

    internal static IResult CreateConfigurationDatabaseUnavailable(HttpContext context, int retryAfterSeconds)
    {
        UnreachableDatabase.Mark(context);
        const string detail = "The server cannot read its configuration from the database. Please try again later.";
        var errorResponse = StandardErrorResponse.ServiceUnavailable(detail, retryAfterSeconds);
        var options = CreateBackpressureOptions(
            context,
            BackpressureMetadata.ConfigurationDatabaseUnavailableCode,
            retryAfterSeconds,
            retryable: true);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse, options);
    }

    public static IResult CreateTooManyRequests(HttpContext context, string detail, int? retryAfterSeconds = null, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.TooManyRequests(detail, retryAfterSeconds, additionalDetails);

        var options = CreateBackpressureOptions(
            context,
            BackpressureMetadata.RateLimitExceededCode,
            retryAfterSeconds,
            retryable: true);

        return StandardErrorResponseFormatter.FormatError(context, errorResponse, options);
    }

    internal static IResult CreateRequestTimeout(HttpContext context, string detail, IReadOnlyList<string>? additionalDetails = null)
    {
        var errorResponse = StandardErrorResponse.RequestTimeout(detail, additionalDetails);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateFromException(HttpContext context, Exception exception, bool includeDebugDetails = false)
    {
        var errorResponse = StandardErrorResponse.FromException(exception, includeDebugDetails);

        ErrorResponseFormatterOptions options = new()
        {
            IncludeDebugInfo = includeDebugDetails
        };

        if (errorResponse.StatusCode == StatusCodes.Status503ServiceUnavailable)
        {
            var retryAfterSeconds = ExceptionMapper.GetRetryAfterSeconds(exception);
            options = CreateBackpressureOptions(
                context,
                BackpressureMetadata.ServiceUnavailableCode,
                retryAfterSeconds,
                retryable: true,
                includeDebugInfo: includeDebugDetails);
        }

        ServerErrorLog.RecordExceptionTelemetry(context, exception, errorResponse.StatusCode);
        return StandardErrorResponseFormatter.FormatError(context, errorResponse, options);
    }

    internal static IResult CreateValidationError(HttpContext context, ValidationException validationException)
    {
        var errorResponse = StandardErrorResponse.BadRequest(
            validationException.Message,
            validationException.Details);

        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    internal static IResult CreateQueryParameterError(HttpContext context, string parameterName, string errorMessage)
    {
        // Use ExceptionMapper's sanitization logic for query parameter errors
        var argumentException = new ArgumentException(errorMessage, parameterName);
        return CreateFromException(context, argumentException, false);
    }

    public static IResult CreateCqlFilterError(HttpContext context, string cqlError)
    {
        var detail = $"Invalid CQL filter syntax: {SanitizeCqlErrorMessage(cqlError)}";
        return CreateBadRequest(context, detail);
    }

    public static IResult CreateGeometryError(HttpContext context, string geometryError)
    {
        var detail = $"Invalid geometry: {geometryError}";
        return CreateBadRequest(context, detail);
    }

    private static string SanitizeCqlErrorMessage(string errorMessage)
        => ErrorMessageSanitizer.Sanitize(errorMessage, "Syntax error in filter expression.");

    private static ErrorResponseFormatterOptions CreateBackpressureOptions(
        HttpContext context,
        string machineCode,
        int? retryAfterSeconds,
        bool retryable,
        bool includeDebugInfo = false)
    {
        var headers = new Dictionary<string, string>
        {
            ["X-Correlation-ID"] = context.TraceIdentifier,
            ["Honua-Retryable"] = retryable.ToString().ToLowerInvariant(),
            [BackpressureMetadata.ErrorCodeKey] = machineCode,
        };

        if (retryAfterSeconds.HasValue)
        {
            headers["Retry-After"] = retryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return new ErrorResponseFormatterOptions
        {
            IncludeDebugInfo = includeDebugInfo,
            AdditionalHeaders = headers,
            MachineCode = machineCode,
            ODataErrorCode = machineCode,
            WfsExceptionCode = machineCode,
            WmsExceptionCode = machineCode,
            Retryable = retryable,
            RetryAfterSeconds = retryAfterSeconds,
        };
    }
}

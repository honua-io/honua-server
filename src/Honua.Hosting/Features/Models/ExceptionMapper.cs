// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Polly.CircuitBreaker;

namespace Honua.Infrastructure.Models;

internal static partial class ExceptionMapper
{
    internal const int DatabaseUnavailableRetryAfterSeconds = 5;
    private const int RegexMatchTimeoutMilliseconds = 200;

    [GeneratedRegex(@"\bSystem\.[\w\.]+", RegexOptions.IgnoreCase, RegexMatchTimeoutMilliseconds)]
    internal static partial Regex SystemTypeNameRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, RegexMatchTimeoutMilliseconds)]
    internal static partial Regex WhitespaceRunRegex();

    public static ExceptionMappingResult Map(Exception exception, bool includeDebugDetails = false)
    {
        var (statusCode, title, safeDetail, details) = MapExceptionCore(exception);

        // Only include exception message in debug details when explicitly enabled.
        // Oversized-body and database-connectivity exceptions are also suppressed because
        // their messages can leak internal limit values, host names, or ports.
        string? debugInfo = null;
        if (includeDebugDetails
            && !IsSafeException(exception)
            && !IsOversizedRequestException(exception)
            && !IsTransientDatabaseFailure(exception))
        {
            debugInfo = exception.Message;
        }

        return new ExceptionMappingResult(statusCode, title, safeDetail, details, debugInfo);
    }

    internal static int? GetRetryAfterSeconds(Exception exception) => exception switch
    {
        ServiceUnavailableException serviceEx => serviceEx.RetryAfterSeconds,
        _ when FindServiceUnavailable(exception) is { } nestedUnavailable => nestedUnavailable.RetryAfterSeconds,
        TemporaryStorageLimitExceededException storageFull => storageFull.RetryAfterSeconds,
        _ when IsTransientDatabaseFailure(exception) => DatabaseUnavailableRetryAfterSeconds,
        _ => null
    };

    internal static bool IsTransientDatabaseFailure(Exception exception)
        => exception is not OperationCanceledException
            && StartupDatabaseResilience.IsTransientDatabaseConnectivityError(exception);

    internal static bool IsRetryableServiceUnavailable(Exception exception)
        => exception is ServiceUnavailableException
            or BrokenCircuitException
            or Honua.Infrastructure.Progress.DistributedProgressStateUnavailableException
            || FindServiceUnavailable(exception) is not null
            || IsTransientDatabaseFailure(exception);

    // A layer that only an administrator can fix (its table changed or its data connection is inactive), or one that the
    // request did not name: request boundaries keep the mapped status and message instead of a generic 500.
    internal static bool IsLayerSourceRefusal(Exception exception)
        => exception is SourceSchemaDriftException or DataConnectionInactiveException
            or Honua.Core.Features.FeatureStore.Services.PublishedLayerNotNamedException;

    public static ServiceError ToServiceError(Exception exception, bool includeDebugDetails = false)
    {
        var result = Map(exception, includeDebugDetails);
        var details = result.Details?.ToList() ?? [];

        if (!string.IsNullOrEmpty(result.DebugInfo))
        {
            details.Add($"Debug: {result.DebugInfo}");
        }

        return ServiceError.Create(
            result.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
            result.Title,
            null,
            details.Count > 0 ? details : null);
    }

    private const string SqlDataExceptionClass = "22";
    private const string SqlDivisionByZero = "22012";

    // SQLSTATE class 22 (data exception): a value in the executed statement could not be
    // evaluated, such as a division by zero, a numeric overflow or a bad conversion. Up-front
    // validation cannot see row values, so these arrive at execution time from the caller's
    // filter, expression or edit values and are client errors.
    internal static bool IsDataException(Exception exception) => FindDataException(exception) is not null;

    internal static string? GetDataExceptionMessage(Exception exception)
        => FindDataException(exception) is { } dataException ? DescribeDataException(dataException) : null;

    private static DbException? FindDataException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: { } sqlState } dataException &&
                sqlState.StartsWith(SqlDataExceptionClass, StringComparison.Ordinal))
            {
                return dataException;
            }
        }

        return null;
    }

    private static string DescribeDataException(DbException dataException) =>
        dataException.SqlState == SqlDivisionByZero
            ? "Division by zero while evaluating the filter or expression. Exclude zero divisors, for example with an additional condition on the divisor."
            : "A value in the request is out of range or could not be converted.";

    private static (int StatusCode, string Title, string Detail, IReadOnlyList<string>? Details) MapExceptionCore(Exception exception)
    {
        // Oversized request bodies / form values surface as framework BadHttpRequestException
        // (request body too large) or InvalidDataException (form key/value/count limits).
        // Map them to 413 with a clean, fixed message so the internal limit values are
        // never leaked to clients.
        if (IsOversizedRequestException(exception))
        {
            return (
                StatusCodes.Status413PayloadTooLarge,
                "Payload Too Large",
                "The request body exceeds the maximum allowed size.",
                null
            );
        }

        if (FindDataException(exception) is { } dataException)
        {
            return (StatusCodes.Status400BadRequest, "Bad Request", DescribeDataException(dataException), null);
        }

        return exception switch
        {
            InvalidPersistedExportProgressException invalidProgress => (
                StatusCodes.Status409Conflict,
                "Invalid persisted export progress",
                invalidProgress.Message,
                null
            ),

            // Domain exceptions with safe messages
            ValidationException validationEx => (
                StatusCodes.Status400BadRequest,
                "Bad Request",
                validationEx.Message, // ValidationException messages are designed to be safe
                validationEx.Details
            ),

            Honua.Core.Features.FeatureStore.Services.PublishedLayerNotNamedException layerNotNamed => (
                StatusCodes.Status400BadRequest,
                "Layer Not Named",
                layerNotNamed.Message,
                null
            ),

            // A source-backed layer's table differs from its published schema; the message names the layer and
            // columns for the client, and only an administrator can fix it.
            SourceSchemaDriftException driftEx => (
                StatusCodes.Status502BadGateway,
                "Layer Source Changed",
                driftEx.Message,
                null
            ),

            Honua.Core.Features.Metadata.Domain.V2.MetadataV2GraphValidationException graphValidation => (
                StatusCodes.Status400BadRequest,
                "Metadata validation failed",
                string.Join(" ", graphValidation.Errors),
                graphValidation.Errors
            ),

            ResourceNotFoundException => (
                StatusCodes.Status404NotFound,
                "Not Found",
                "The requested resource was not found.",
                null
            ),

            ResourceConflictException => (
                StatusCodes.Status409Conflict,
                "Conflict",
                "The request could not be completed due to a conflict with the current state.",
                null
            ),

            DataConnectionInactiveException => (
                StatusCodes.Status503ServiceUnavailable,
                "Data connection inactive",
                DataConnectionInactiveException.ClientMessage,
                null
            ),

            ServiceUnavailableException serviceEx => (
                StatusCodes.Status503ServiceUnavailable,
                "Service Unavailable",
                "The service is temporarily unavailable. Please try again later.",
                serviceEx.RetryAfterSeconds.HasValue
                    ? [$"Retry-After: {serviceEx.RetryAfterSeconds}s"]
                    : null
            ),

            _ when FindServiceUnavailable(exception) is { } nestedUnavailable => (
                StatusCodes.Status503ServiceUnavailable,
                "Service Unavailable",
                "The service is temporarily unavailable. Please try again later.",
                nestedUnavailable.RetryAfterSeconds.HasValue
                    ? [$"Retry-After: {nestedUnavailable.RetryAfterSeconds}s"]
                    : null
            ),

            BrokenCircuitException => (
                StatusCodes.Status503ServiceUnavailable,
                "Service Unavailable",
                "The service is temporarily unavailable. Please try again later.",
                null
            ),

            // Internal null/range argument guards indicate a server defect rather than a client error.
            ArgumentNullException or ArgumentOutOfRangeException => (
                StatusCodes.Status500InternalServerError,
                "Internal Server Error",
                "An unexpected error occurred while processing the request.",
                null
            ),

            ArgumentException argEx when IsQueryParameterException(argEx) => (
                StatusCodes.Status400BadRequest,
                "Bad Request",
                SanitizeQueryParameterMessage(argEx.Message),
                null
            ),

            ArgumentException => (
                StatusCodes.Status400BadRequest,
                "Bad Request",
                "Invalid request parameters.",
                null
            ),

            InvalidOperationException invalidOperationEx when IsAuthenticationInvalidOperation(invalidOperationEx) => (
                StatusCodes.Status401Unauthorized,
                "Unauthorized",
                "Authentication is required to access this resource.",
                null
            ),

            // Shared progress state is transiently unreachable (the type's contract): the
            // caller must retry, so answer 503 rather than a server-bug 500.
            Honua.Infrastructure.Progress.DistributedProgressStateUnavailableException => (
                StatusCodes.Status503ServiceUnavailable,
                "Service Unavailable",
                "The service is temporarily unavailable. Please try again later.",
                null
            ),

            // Transient database connectivity, failover, or pool-exhaustion failures are
            // temporary outages rather than server bugs; return a retryable 503.
            _ when IsTransientDatabaseFailure(exception) => (
                StatusCodes.Status503ServiceUnavailable,
                "Service Unavailable",
                "The service is temporarily unavailable. Please try again later.",
                [$"Retry-After: {DatabaseUnavailableRetryAfterSeconds}s"]
            ),

            InvalidOperationException => (
                StatusCodes.Status500InternalServerError,
                "Internal Server Error",
                "An unexpected error occurred while processing the request.",
                null
            ),

            BadHttpRequestException => (
                StatusCodes.Status400BadRequest,
                "Bad Request",
                "Invalid request body.",
                null
            ),

            JsonException => (
                StatusCodes.Status400BadRequest,
                "Bad Request",
                "Invalid JSON payload.",
                null
            ),

            ResourceAccessDeniedException => (
                StatusCodes.Status403Forbidden,
                "Forbidden",
                "The operation is not permitted for this resource.",
                null
            ),

            UnauthorizedAccessException => (
                StatusCodes.Status401Unauthorized,
                "Unauthorized",
                "Authentication is required to access this resource.",
                null
            ),

            NotSupportedException => (
                StatusCodes.Status405MethodNotAllowed,
                "Method Not Allowed",
                "The requested operation is not supported.",
                null
            ),

            OperationCanceledException => (
                StatusCodes.Status408RequestTimeout,
                "Request Timeout",
                "The request was cancelled or timed out.",
                null
            ),

            TimeoutException => (
                StatusCodes.Status408RequestTimeout,
                "Request Timeout",
                "The request timed out.",
                null
            ),

            // Default - hide all internal details
            _ => (
                StatusCodes.Status500InternalServerError,
                "Internal Server Error",
                "An unexpected error occurred while processing the request.",
                null
            )
        };
    }

    // A framework body-limit exception is mapped to 413 without echoing the internal limit values in the framework message.
    private static bool IsOversizedRequestException(Exception exception)
    {
        // Request body limit (MaxRequestBodySize) surfaces as BadHttpRequestException with
        // StatusCode 413.
        if (exception is BadHttpRequestException badRequest &&
            badRequest.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return true;
        }

        // Form key/value length, value count, and multipart body length limits surface as
        // InvalidDataException. Match on the framework's "limit ... exceeded" message shape
        // rather than the exact wording so future framework revisions stay covered.
        if (exception is InvalidDataException invalidData &&
            !string.IsNullOrEmpty(invalidData.Message) &&
            invalidData.Message.Contains("limit", StringComparison.OrdinalIgnoreCase) &&
            invalidData.Message.Contains("exceeded", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static ServiceUnavailableException? FindServiceUnavailable(Exception exception)
    {
        if (exception is ServiceUnavailableException direct)
        {
            return direct;
        }

        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (FindServiceUnavailable(inner) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        return exception.InnerException is not null
            ? FindServiceUnavailable(exception.InnerException)
            : null;
    }

    private static bool IsSafeException(Exception exception)
    {
        return exception is InvalidPersistedExportProgressException
            || exception is ValidationException
            || exception is Honua.Core.Features.Metadata.Domain.V2.MetadataV2GraphValidationException
            || exception is ResourceNotFoundException
            || exception is ResourceConflictException
            || exception is ServiceUnavailableException
            || FindServiceUnavailable(exception) is not null
            || exception is SourceSchemaDriftException
            || exception is DataConnectionInactiveException;
    }

    private static bool IsAuthenticationInvalidOperation(InvalidOperationException ex)
    {
        if (string.IsNullOrWhiteSpace(ex.Message))
        {
            return false;
        }

        return ex.Message.StartsWith("IDX", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsQueryParameterException(ArgumentException ex)
    {
        // Check for common query parameter validation patterns
        var message = ex.Message;
        return message.Contains("filter", StringComparison.OrdinalIgnoreCase)
            || message.Contains("query", StringComparison.OrdinalIgnoreCase)
            || message.Contains("parameter", StringComparison.OrdinalIgnoreCase)
            || message.Contains("orderby", StringComparison.OrdinalIgnoreCase)
            || message.Contains("CQL", StringComparison.OrdinalIgnoreCase)
            || message.Contains("bbox", StringComparison.OrdinalIgnoreCase)
            || message.Contains("datetime", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeQueryParameterMessage(string message)
    {
        // Extract just the error type without exposing internal details
        // Look for common patterns and extract the relevant part
        if (message.Contains("CQL", StringComparison.OrdinalIgnoreCase))
        {
            // For CQL errors, extract the parsing error portion
            var colonIndex = message.IndexOf(':');
            if (colonIndex > 0 && colonIndex < message.Length - 1)
            {
                var errorPart = message[(colonIndex + 1)..].Trim();
                errorPart = SanitizeCqlErrorDetail(errorPart);
                // Limit length to prevent overly detailed messages
                if (errorPart.Length > 200)
                {
                    errorPart = errorPart[..200] + "...";
                }
                return $"Invalid CQL filter syntax: {errorPart}";
            }
            return "Invalid CQL filter syntax.";
        }

        if (message.Contains("bbox", StringComparison.OrdinalIgnoreCase))
        {
            return "Invalid bbox parameter format.";
        }

        if (message.Contains("$orderby", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = message.Trim();
            if (trimmed.Length > 200)
            {
                trimmed = trimmed[..200] + "...";
            }
            return trimmed;
        }

        if (message.Contains("orderby", StringComparison.OrdinalIgnoreCase))
        {
            return "Invalid orderBy parameter.";
        }

        if (message.Contains("datetime", StringComparison.OrdinalIgnoreCase))
        {
            return "Invalid datetime parameter format.";
        }

        // Generic safe message for other parameter errors
        return "Invalid query parameter value.";
    }

    private static string SanitizeCqlErrorDetail(string errorPart)
    {
        if (string.IsNullOrWhiteSpace(errorPart))
        {
            return "Syntax error in filter expression.";
        }

        try
        {
            var sanitized = SystemTypeNameRegex().Replace(errorPart, string.Empty);
            sanitized = sanitized.Replace("Exception", string.Empty, StringComparison.OrdinalIgnoreCase);
            sanitized = WhitespaceRunRegex().Replace(sanitized, " ").Trim();
            return string.IsNullOrWhiteSpace(sanitized) ? "Syntax error in filter expression." : sanitized;
        }
        catch (RegexMatchTimeoutException)
        {
            return "Syntax error in filter expression.";
        }
    }
}

internal readonly record struct ExceptionMappingResult(
    int StatusCode,
    string Title,
    string Detail,
    IReadOnlyList<string>? Details,
    string? DebugInfo);

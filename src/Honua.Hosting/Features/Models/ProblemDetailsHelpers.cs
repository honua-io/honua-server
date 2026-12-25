// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Validation.Contracts;

namespace Honua.Infrastructure.Models;

internal static class ProblemDetailsHelpers
{
    internal const string ContentType = "application/problem+json";
    internal const string AdminType = "https://honua.io/problems/admin";
    private const string ValidationType = "https://honua.io/problems/validation";

    public static IResult CreateAdminProblem(HttpContext context, int statusCode, string detail)
        => CreateProblem(context, AdminType, statusCode, GetTitle(statusCode), detail);

    public static IResult CreateAdminProblem(HttpContext context, int statusCode, string title, string detail)
        => CreateProblem(context, AdminType, statusCode, title, detail);

    public static IResult CreateAdminUnavailable(HttpContext context, Exception cause, string detail)
        => CreateLoggedAdminProblem(context, cause, (StatusCodes.Status503ServiceUnavailable, detail));

    public static IResult CreateAdminServerError(HttpContext context, Exception cause, string detail)
        => CreateLoggedAdminProblem(context, cause, (StatusCodes.Status500InternalServerError, detail));

    private static IResult CreateLoggedAdminProblem(HttpContext context, Exception cause, (int StatusCode, string Detail) answer)
    {
        ServerErrorLog.Record(context, cause, answer.StatusCode);
        return CreateAdminProblem(context, answer.StatusCode, answer.Detail);
    }

    public static ProblemDetailsResponse CreateAdminProblemDetails(HttpContext context, int statusCode, string detail)
        => CreateProblemDetails(AdminType, statusCode, GetTitle(statusCode), detail, BuildInstance(context), context);

    public static ProblemDetailsResponse CreateAdminProblemDetails(HttpContext context, int statusCode, string title, string detail)
        => CreateProblemDetails(AdminType, statusCode, title, detail, BuildInstance(context), context);

    public static IResult ToResult(ProblemDetailsResponse problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        return Results.Json(
            problem,
            ProblemJsonContext.Default.ProblemDetailsResponse,
            statusCode: problem.Status,
            contentType: ContentType);
    }

    public static IResult CreateAdminProblem(int statusCode, string title, string detail, string? instance = null)
        => CreateProblem(AdminType, statusCode, title, detail, instance);

    public static IResult CreateValidationProblem(
        HttpContext context,
        int statusCode,
        IReadOnlyList<FieldValidationError> errors,
        string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(errors);

        var instance = BuildInstance(context);
        var resolvedDetail = detail ?? BuildValidationDetail(errors.Count);
        var problemDetails = CreateProblemDetails(
            ValidationType,
            statusCode,
            GetTitle(statusCode),
            resolvedDetail,
            instance,
            context) with
        {
            Errors = errors,
        };

        return Results.Json(
            problemDetails,
            ProblemJsonContext.Default.ProblemDetailsResponse,
            statusCode: statusCode,
            contentType: ContentType);
    }

    private static string BuildValidationDetail(int errorCount)
        => errorCount == 1
            ? "1 validation error occurred."
            : string.Create(CultureInfo.InvariantCulture, $"{errorCount} validation errors occurred.");

    public static IResult CreateProblem(HttpContext context, string type, int statusCode, string title, string detail)
    {
        var instance = BuildInstance(context);
        var problemDetails = CreateProblemDetails(type, statusCode, title, detail, instance, context);

        return Results.Json(
            problemDetails,
            ProblemJsonContext.Default.ProblemDetailsResponse,
            statusCode: statusCode,
            contentType: ContentType);
    }

    public static IResult CreateProblem(HttpContext context, string type, int statusCode, string title, string detail, string code)
        => CreateProblem(context, type, statusCode, title, detail, code, retryable: null, retryAfterSeconds: null);

    public static IResult CreateProblem(
        HttpContext context,
        string type,
        int statusCode,
        string title,
        string detail,
        string code,
        bool? retryable,
        int? retryAfterSeconds)
    {
        var instance = BuildInstance(context);
        var problemDetails = CreateProblemDetails(type, statusCode, title, detail, instance, context) with
        {
            Code = code,
            Retryable = retryable,
            RetryAfterSeconds = retryAfterSeconds,
        };

        return Results.Json(
            problemDetails,
            ProblemJsonContext.Default.ProblemDetailsResponse,
            statusCode: statusCode,
            contentType: ContentType);
    }

    // Pass no capability id when the manifest has none for this surface, because a client that follows an unrelated id would land on a claim that contradicts the refusal.
    public static IResult CreateCapabilityUnavailableProblem(
        HttpContext context,
        string detail,
        string? missingDependency,
        string remediation,
        string remediationRef,
        string? capability = null,
        string? errorCode = null,
        string? missingEntitlement = null)
    {
        var problemDetails = CreateProblemDetails(
            CapabilityUnavailableCodes.ProblemType,
            StatusCodes.Status503ServiceUnavailable,
            CapabilityUnavailableCodes.Title,
            detail,
            BuildInstance(context),
            context) with
        {
            Code = errorCode ?? CapabilityUnavailableCodes.ErrorCode,
            Capability = capability,
            MissingDependency = missingDependency,
            MissingEntitlement = missingEntitlement,
            Remediation = remediation,
            RemediationRef = remediationRef,
        };

        return Results.Json(
            problemDetails,
            ProblemJsonContext.Default.ProblemDetailsResponse,
            statusCode: StatusCodes.Status503ServiceUnavailable,
            contentType: ContentType);
    }

    public static IResult CreateProblem(string type, int statusCode, string title, string detail, string? instance = null)
    {
        var problemDetails = CreateProblemDetails(type, statusCode, title, detail, instance, context: null);

        return Results.Json(
            problemDetails,
            ProblemJsonContext.Default.ProblemDetailsResponse,
            statusCode: statusCode,
            contentType: ContentType);
    }

    private static string? BuildInstance(HttpContext context)
    {
        if (!context.Request.Path.HasValue)
        {
            return null;
        }

        return context.Request.Path.Value ?? string.Empty;
    }

    private static ProblemDetailsResponse CreateProblemDetails(
        string type,
        int statusCode,
        string title,
        string detail,
        string? instance,
        HttpContext? context)
    {
        var correlationId = context?.TraceIdentifier;
        var timestamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        return new ProblemDetailsResponse
        {
            Type = type,
            Title = title,
            Status = statusCode,
            Detail = detail,
            Instance = instance,
            CorrelationId = correlationId,
            Timestamp = timestamp
        };
    }

    internal static string GetTitle(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "Bad Request",
        StatusCodes.Status401Unauthorized => "Unauthorized",
        StatusCodes.Status402PaymentRequired => "Payment Required",
        StatusCodes.Status403Forbidden => "Forbidden",
        StatusCodes.Status404NotFound => "Not Found",
        StatusCodes.Status405MethodNotAllowed => "Method Not Allowed",
        StatusCodes.Status408RequestTimeout => "Request Timeout",
        StatusCodes.Status409Conflict => "Conflict",
        StatusCodes.Status413PayloadTooLarge => "Payload Too Large",
        StatusCodes.Status415UnsupportedMediaType => "Unsupported Media Type",
        StatusCodes.Status429TooManyRequests => "Too Many Requests",
        StatusCodes.Status500InternalServerError => "Internal Server Error",
        StatusCodes.Status503ServiceUnavailable => "Service Unavailable",
        _ => "Error"
    };
}

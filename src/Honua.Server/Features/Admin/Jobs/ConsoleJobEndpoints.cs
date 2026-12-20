// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.Diagnostics;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin.Jobs;

internal static class ConsoleJobEndpoints
{
    public static void MapConsoleJobEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/jobs")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Jobs")
            .WithDescription("Console job runner observability")
            .RequireAdminAuthorization();

        group.MapGet("", HandleListJobs)
            .WithName("ListConsoleJobs")
            .WithSummary("List durable execution jobs")
            .Produces<ConsoleJobListResponse>();

        group.MapGet("/{jobId}", HandleGetJob)
            .WithName("GetConsoleJob")
            .WithSummary("Get durable execution job detail")
            .Produces<ConsoleJobDetail>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{jobId}/logs", HandleGetLogs)
            .WithName("GetConsoleJobLogs")
            .WithSummary("Get durable execution job logs")
            .Produces<ConsoleJobLogPageResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{jobId}/artifacts", HandleGetArtifacts)
            .WithName("GetConsoleJobArtifacts")
            .WithSummary("Get durable execution job artifacts")
            .Produces<ConsoleJobArtifactPageResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{jobId}/actions", HandleGetActions)
            .WithName("GetConsoleJobActions")
            .WithSummary("Get durable execution job control actions")
            .Produces<ConsoleJobActionsResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{jobId}/steps", HandleGetSteps)
            .WithName("GetConsoleJobSteps")
            .WithSummary("Get the sanitized per-step glass-box (command/timeline) for a durable execution job")
            .Produces<ConsoleJobStepsResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{jobId}/diagnostics", HandleGetDiagnostics)
            .WithName("GetConsoleJobDiagnostics")
            .WithSummary("Get the versioned job diagnostics projection: release identity, lifecycle phase, attempt and worker liveness, structured failure, steps, recent events, artifact availability and disclosed evidence gaps")
            .Produces<ConsoleJobDiagnostics>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/{jobId}/diagnostics/bundle", HandleExportDiagnosticBundle)
            .WithName("ExportConsoleJobDiagnosticBundle")
            .WithSummary("Export a versioned GP diagnostic bundle (honua.gp-diagnostic-evidence/v1) with explicit input selection and server-recorded authorization")
            .Produces(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/{jobId}/cancel", HandleCancel)
            .WithName("CancelConsoleJob")
            .WithSummary("Cancel a durable execution job")
            .Produces<ConsoleJobControlResponse>()
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);

        group.MapPost("/{jobId}/retry", HandleRetry)
            .WithName("RetryConsoleJob")
            .WithSummary("Retry a failed or cancelled durable execution job")
            .Produces<ConsoleJobControlResponse>()
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> HandleListJobs(
        HttpContext context,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var authResult = await AuthorizeReadAsync(context, resourceId: null).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        if (!TryParseQuery(context.Request.Query, out var query, out var error))
        {
            return BadRequest(error);
        }

        try
        {
            var response = await service.ListAsync(context, query, cancellationToken).ConfigureAwait(false);
            return Results.Json(response, ConsoleJobJsonContext.Default.ConsoleJobListResponse);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (ConsoleJobServiceUnavailableException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static async Task<IResult> HandleGetJob(
        HttpContext context,
        string jobId,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var authResult = await AuthorizeReadAsync(context, jobId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        try
        {
            var response = await service.GetDetailAsync(context, jobId, cancellationToken).ConfigureAwait(false);
            if (response == null)
            {
                return NotFound(jobId);
            }

            SetCorrelationHeader(context, response.CorrelationId);
            return Results.Json(response, ConsoleJobJsonContext.Default.ConsoleJobDetail);
        }
        catch (ConsoleJobServiceUnavailableException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static async Task<IResult> HandleGetLogs(
        HttpContext context,
        string jobId,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var authResult = await AuthorizeReadAsync(context, jobId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        try
        {
            var response = await service.GetLogsAsync(
                    context,
                    jobId,
                    cursor,
                    limit ?? 100,
                    cancellationToken)
                .ConfigureAwait(false);
            if (response == null)
            {
                return NotFound(jobId);
            }

            SetCorrelationHeader(context, response.CorrelationId);
            return Results.Json(response, ConsoleJobJsonContext.Default.ConsoleJobLogPageResponse);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (ConsoleJobServiceUnavailableException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static async Task<IResult> HandleGetArtifacts(
        HttpContext context,
        string jobId,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var authResult = await AuthorizeReadAsync(context, jobId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        try
        {
            var response = await service.GetArtifactsAsync(
                    context,
                    jobId,
                    cursor,
                    limit ?? 100,
                    cancellationToken)
                .ConfigureAwait(false);
            if (response == null)
            {
                return NotFound(jobId);
            }

            SetCorrelationHeader(context, response.CorrelationId);
            return Results.Json(response, ConsoleJobJsonContext.Default.ConsoleJobArtifactPageResponse);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (ConsoleJobServiceUnavailableException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static async Task<IResult> HandleGetActions(
        HttpContext context,
        string jobId,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var authResult = await AuthorizeReadAsync(context, jobId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        try
        {
            var response = await service.GetActionsAsync(context, jobId, cancellationToken).ConfigureAwait(false);
            if (response == null)
            {
                return NotFound(jobId);
            }

            SetCorrelationHeader(context, response.CorrelationId);
            return Results.Json(response, ConsoleJobJsonContext.Default.ConsoleJobActionsResponse);
        }
        catch (ConsoleJobServiceUnavailableException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static async Task<IResult> HandleGetSteps(
        HttpContext context,
        string jobId,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var authResult = await AuthorizeReadAsync(context, jobId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        try
        {
            var response = await service.GetStepsAsync(context, jobId, cancellationToken).ConfigureAwait(false);
            if (response == null)
            {
                return NotFound(jobId);
            }

            SetCorrelationHeader(context, response.CorrelationId);
            return Results.Json(response, ConsoleJobJsonContext.Default.ConsoleJobStepsResponse);
        }
        catch (ConsoleJobServiceUnavailableException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static async Task<IResult> HandleGetDiagnostics(
        HttpContext context,
        string jobId,
        [FromQuery] int? events,
        [FromQuery] string? eventCursor,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var authResult = await AuthorizeReadAsync(context, jobId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        if (events is < 1 or > ConsoleJobService.MaxDiagnosticEventLimit)
        {
            return BadRequest($"events must be between 1 and {ConsoleJobService.MaxDiagnosticEventLimit}.");
        }

        try
        {
            var response = await service.GetDiagnosticsAsync(context, jobId, events, eventCursor, cancellationToken).ConfigureAwait(false);
            if (response == null)
            {
                return NotFound(jobId);
            }

            SetCorrelationHeader(context, response.CorrelationId);
            return Results.Json(response, ConsoleJobJsonContext.Default.ConsoleJobDiagnostics);
        }
        catch (ArgumentException)
        {
            return BadRequest("Invalid diagnostic event cursor.");
        }
        catch (ConsoleJobServiceUnavailableException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static async Task<IResult> HandleExportDiagnosticBundle(
        HttpContext context,
        string jobId,
        [FromServices] IConsoleJobService service)
    {
        SetNoStore(context);
        var authResult = await AuthorizeReadAsync(context, jobId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        var (request, parseError) = await ReadBundleRequestAsync(context).ConfigureAwait(false);
        if (parseError is not null)
        {
            return parseError;
        }

        var export = new ConsoleJobDiagnosticBundleExportParams { JobId = jobId, Request = request! };
        return await ExecuteBundleExportAsync(context, service, export).ConfigureAwait(false);
    }

    private static async Task<(ConsoleJobDiagnosticBundleRequest? Request, IResult? Error)> ReadBundleRequestAsync(
        HttpContext context)
    {
        try
        {
            var request = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                ConsoleJobJsonContext.Default.ConsoleJobDiagnosticBundleRequest,
                context.RequestAborted).ConfigureAwait(false);
            return request is null
                ? (null, BadRequest("Request body is required and must explicitly specify includeInputData."))
                : (request, null);
        }
        catch (JsonException)
        {
            return (null, BadRequest("Request body must be a valid diagnostic bundle export JSON object."));
        }
    }

    private static async Task<IResult> ExecuteBundleExportAsync(
        HttpContext context,
        IConsoleJobService service,
        ConsoleJobDiagnosticBundleExportParams export)
    {
        try
        {
            var result = await service.ExportDiagnosticBundleAsync(context, export, context.RequestAborted)
                .ConfigureAwait(false);
            if (result is null)
            {
                return NotFound(export.JobId);
            }

            SetCorrelationHeader(context, result.CorrelationId);
            return Results.Content(result.BundleJson, "application/json", Encoding.UTF8);
        }
        catch (Exception ex) when (ex is ConsoleJobApprovalRequiredException
            or GpDiagnosticExportUnauthorizedException
            or GpDiagnosticBundleException
            or ArgumentException
            or ConsoleJobServiceUnavailableException)
        {
            return MapBundleExportError(ex);
        }
    }

    private static IResult MapBundleExportError(Exception exception)
        => exception switch
        {
            ConsoleJobApprovalRequiredException approval => approval.Result,
            GpDiagnosticExportUnauthorizedException => ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status403Forbidden,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status403Forbidden),
                "Input data export requires execute permission and an attributable operator identity."),
            GpDiagnosticBundleException => BadRequest("Diagnostic bundle envelope or requested input selection is invalid."),
            ArgumentException argument => BadRequest(argument.Message),
            ConsoleJobServiceUnavailableException unavailable => Unavailable(unavailable.Message),
            _ => throw new InvalidOperationException("Unexpected diagnostic bundle error.", exception),
        };

    private static async Task<IResult> HandleCancel(
        HttpContext context,
        string jobId,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        return await HandleControl(context, jobId, service.CancelAsync, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleRetry(
        HttpContext context,
        string jobId,
        [FromServices] IConsoleJobService service,
        CancellationToken cancellationToken)
    {
        return await HandleControl(context, jobId, service.RetryAsync, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleControl(
        HttpContext context,
        string jobId,
        Func<HttpContext, string, CancellationToken, Task<ConsoleJobControlResponse?>> action,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var authResult = await AuthorizeExecuteAsync(context, jobId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        try
        {
            var response = await action(context, jobId, cancellationToken).ConfigureAwait(false);
            if (response == null)
            {
                return NotFound(jobId);
            }

            SetCorrelationHeader(context, response.CorrelationId);
            return Results.Json(response, ConsoleJobJsonContext.Default.ConsoleJobControlResponse);
        }
        catch (ConsoleJobApprovalRequiredException ex)
        {
            return ex.Result;
        }
        catch (ConsoleJobConflictException ex)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status409Conflict,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
                ex.Message);
        }
        catch (ConsoleJobNotFoundException)
        {
            return NotFound(jobId);
        }
        catch (ConsoleJobServiceUnavailableException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static bool TryParseQuery(IQueryCollection query, out ConsoleJobQueryRequest request, out string error)
    {
        request = new ConsoleJobQueryRequest();
        error = string.Empty;

        if (!QueryFilterParsers.TryParseEnumList<ExecutionJobStatus>(query, "status", out var statuses, out var parseError) ||
            !QueryFilterParsers.TryParseDateTimeOffset(query, "from", out var from, out parseError) ||
            !QueryFilterParsers.TryParseDateTimeOffset(query, "to", out var to, out parseError) ||
            !QueryFilterParsers.TryParseInt(query, "limit", out var limit, out parseError))
        {
            error = parseError;
            return false;
        }

        ExecutionJobKind? kind = null;
        var rawKind = QueryFilterParsers.GetString(query, "kind");
        if (!string.IsNullOrWhiteSpace(rawKind))
        {
            if (!QueryFilterParsers.TryParseDefinedEnum<ExecutionJobKind>(rawKind, out var parsedKind))
            {
                error = $"'kind' contains unsupported value '{rawKind}'.";
                return false;
            }

            kind = parsedKind;
        }

        request = new ConsoleJobQueryRequest
        {
            Statuses = statuses ?? Array.Empty<ExecutionJobStatus>(),
            Kind = kind,
            Backend = QueryFilterParsers.GetString(query, "backend"),
            Queue = QueryFilterParsers.GetString(query, "queue"),
            RequestedBy = QueryFilterParsers.GetString(query, "actor")
                ?? QueryFilterParsers.GetString(query, "requestedBy"),
            CorrelationId = QueryFilterParsers.GetString(query, "correlationId"),
            TraceId = QueryFilterParsers.GetString(query, "traceId"),
            DefinitionId = QueryFilterParsers.GetString(query, "definitionId"),
            ResourceRef = QueryFilterParsers.GetString(query, "resourceRef"),
            Environment = QueryFilterParsers.GetString(query, "environment"),
            Server = QueryFilterParsers.GetString(query, "server"),
            ReleaseId = QueryFilterParsers.GetString(query, "releaseId"),
            ChangeSetId = QueryFilterParsers.GetString(query, "changeSetId"),
            AlertId = QueryFilterParsers.GetString(query, "alertId"),
            CreatedFrom = from,
            CreatedTo = to,
            Cursor = QueryFilterParsers.GetString(query, "cursor"),
            Limit = limit ?? 50
        };

        return true;
    }

    private static Task<IResult?> AuthorizeReadAsync(HttpContext context, string? resourceId)
    {
        var gate = context.RequestServices.GetRequiredService<OperatorApprovalGate>();
        return gate.EvaluateAuthorizationAsync(
            context,
            OperatorResourceType.Job,
            OperatorOperation.Read,
            resourceId);
    }

    private static Task<IResult?> AuthorizeExecuteAsync(HttpContext context, string resourceId)
    {
        var gate = context.RequestServices.GetRequiredService<OperatorApprovalGate>();
        return gate.EvaluateAuthorizationAsync(
            context,
            OperatorResourceType.Job,
            OperatorOperation.Execute,
            resourceId);
    }

    private static IResult BadRequest(string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            detail);

    private static IResult NotFound(string jobId)
        => ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status404NotFound,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
            $"Job '{jobId}' was not found.");

    private static IResult Unavailable(string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status503ServiceUnavailable,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
            detail);

    private static void SetNoStore(HttpContext context)
        => context.Response.Headers.CacheControl = "no-store";

    private static void SetCorrelationHeader(HttpContext context, string? correlationId)
    {
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            context.Response.Headers["X-Correlation-Id"] = correlationId;
        }
    }
}

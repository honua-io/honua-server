// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin.Scene;

// Turns a scene limit or a refused staged upload into its typed problem response and gives back the capacity of a request that
// was refused after admission but before its job started.
internal sealed class SceneJobBudgetFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var budget = http.RequestServices.GetRequiredService<SceneJobBudget>();
        var unstartedOutcome = SceneJobOutcome.Failed;
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (SceneLimitExceededException ex)
        {
            unstartedOutcome = SceneJobOutcome.LimitExceeded;
            return CreateLimitProblem(http, ex.Diagnostic);
        }
        catch (StagedUploadException ex)
        {
            return StagedUploadProblems.From(http, ex);
        }
        catch (ServiceUnavailableException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(http, StatusCodes.Status503ServiceUnavailable,
                "Scene processing is temporarily unavailable; please retry.");
        }
        finally
        {
            await budget.ReleaseUnstartedAsync(
                http.RequestAborted.IsCancellationRequested ? SceneJobOutcome.Cancelled : unstartedOutcome)
                .ConfigureAwait(false);
        }
    }

    // Handlers map unexpected failures to a generic 500; these carry their own response.
    internal static bool HasOwnResponse(Exception exception)
        => exception is SceneLimitExceededException or ServiceUnavailableException or StagedUploadException;

    internal static ProblemLimit ToProblemLimit(SceneLimitDiagnostic diagnostic)
        => new()
        {
            Name = diagnostic.Name,
            Scope = diagnostic.Scope,
            Maximum = diagnostic.Maximum,
            Requested = diagnostic.Requested,
        };

    private static IResult CreateLimitProblem(HttpContext context, SceneLimitDiagnostic diagnostic)
    {
        var (status, title) = ResolveStatus(diagnostic.Code);
        if (diagnostic.RetryAfterSeconds is { } seconds)
        {
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        return ProblemDetailsHelpers.ToResult(
            ProblemDetailsHelpers.CreateAdminProblemDetails(context, status, title, diagnostic.Message) with
            {
                Code = diagnostic.Code,
                Retryable = diagnostic.RetryAfterSeconds is not null,
                RetryAfterSeconds = diagnostic.RetryAfterSeconds,
                Limit = ToProblemLimit(diagnostic),
            });
    }

    private static (int Status, string Title) ResolveStatus(string code) => code switch
    {
        SceneGenerationErrorCodes.CapacityExhausted => (StatusCodes.Status429TooManyRequests, "Too Many Requests"),
        SceneGenerationErrorCodes.StorageExhausted => (StatusCodes.Status507InsufficientStorage, "Insufficient Storage"),
        SceneGenerationErrorCodes.DurationLimitExceeded => (StatusCodes.Status422UnprocessableEntity, "Unprocessable Content"),
        _ => (StatusCodes.Status413PayloadTooLarge, "Payload Too Large"),
    };
}

internal static class SceneJobBudgetEndpointExtensions
{
    public static RouteHandlerBuilder EnforceSceneJobBudget(this RouteHandlerBuilder route)
        => route
            .AddEndpointFilter<SceneJobBudgetFilter>()
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status507InsufficientStorage);

    public static RouteHandlerBuilder AcceptStagedUpload(this RouteHandlerBuilder route)
        => route
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone);
}

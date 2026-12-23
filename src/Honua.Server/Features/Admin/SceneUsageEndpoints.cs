// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static class SceneUsageEndpoints
{
    public static IEndpointRouteBuilder MapSceneUsageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/scenes/usage")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Scene Workflows")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        _ = group.MapGet("/", HandleGetUsage)
            .WithName("GetSceneUsage")
            .WithSummary("Get scene job limits, capacity in use and stored scene bytes for the deployment.")
            .Produces<SceneUsageResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return endpoints;
    }

    private static async Task<IResult> HandleGetUsage(
        HttpContext context,
        [FromServices] ISceneJobLedger ledger,
        [FromServices] SceneJobAdmissionControl admission,
        CancellationToken cancellationToken)
    {
        try
        {
            var usage = await ledger.ReadUsageAsync(cancellationToken).ConfigureAwait(false);
            return Results.Json(ToResponse(usage, admission.Budgets), SceneWorkflowJsonContext.Default.SceneUsageResponse);
        }
        catch (ServiceUnavailableException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status503ServiceUnavailable,
                "Scene usage is temporarily unavailable; please retry.");
        }
    }

    private static SceneUsageResponse ToResponse(SceneUsage usage, SceneBudgetOptions budgets) => new()
    {
        Limits = new SceneBudgetLimits
        {
            MaxOutputBytes = budgets.MaxOutputBytes,
            MaxOutputObjects = budgets.MaxOutputObjects,
            MaxPointCount = budgets.MaxPointCount,
            MaxPreparationDurationSeconds = (long)budgets.MaxPreparationDuration.TotalSeconds,
            MaxJobDurationSeconds = (long)budgets.MaxJobDuration.TotalSeconds,
            MaxRunningJobs = budgets.MaxRunningJobs,
            MaxAdmittedJobs = budgets.MaxAdmittedJobs,
            MaxAdmittedBytes = budgets.MaxAdmittedBytes,
            MaxDeploymentJobs = budgets.MaxDeploymentJobs,
            MaxDeploymentInFlightBytes = budgets.MaxDeploymentInFlightBytes,
            MaxStoredBytes = budgets.MaxStoredBytes,
        },
        InFlight = new SceneInFlightUsage(
            usage.InFlightSources.Count,
            usage.InFlightSources.Bytes,
            usage.InFlightOutputBytes),
        Storage = new SceneStorageUsage
        {
            StoredBytes = usage.StoredBytes,
            Active = ToTotal(usage.Active),
            Superseded = ToTotal(usage.Superseded),
            Abandoned = ToTotal(usage.Abandoned),
            Reclaimed = ToTotal(usage.Reclaimed),
        },
        UnmeteredScenes = usage.UnmeteredScenes,
    };

    private static SceneStorageTotal ToTotal(SceneUsageTotal total) => new(total.Count, total.Bytes);
}

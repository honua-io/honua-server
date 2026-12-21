// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class DeployControlEndpoints
{
    private static async Task<IResult> HandleReleaseRestoreCell(
        string operationId,
        [FromBody] ReleaseRestoreCellRequest? request,
        [FromServices] DeployWorkflowService deployWorkflowService,
        HttpContext context)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        try
        {
            var restore = await deployWorkflowService.ReleaseRestoreCellAsync(
                    operationId,
                    Honua.Infrastructure.Security.CanonicalSecurityActor.Resolve(context.User)?.ActorId,
                    request?.Reason,
                    context.RequestAborted)
                .ConfigureAwait(false);
            if (restore is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status404NotFound,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                    $"Restore operation '{operationId}' was not found.");
            }

            return Results.Json(MapOperationResponse(restore), DeployControlJsonContext.Default.DeployOperationResponse);
        }
        catch (HumanApprovalRequiredException exception)
        {
            return DeployHumanApprovalDenied(exception);
        }
        catch (ResourceConflictException exception)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status409Conflict,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
                exception.Message);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                detail: DeployControlUnavailableMessage,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    // A restore fence names the restore and how to release it; other conflicts stay generic.
    private static IResult DeployConflict(ResourceConflictException exception)
        => ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status409Conflict,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
            RestoreDeployAdmission.IsCellFence(exception) ? exception.Message : DeployConflictMessage);
}

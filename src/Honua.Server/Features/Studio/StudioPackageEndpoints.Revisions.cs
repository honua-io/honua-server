// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Studio.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Studio;

internal static partial class StudioPackageEndpoints
{
    private static void MapDraftRevisionEndpoints(IEndpointRouteBuilder group)
    {
        group.MapGet("/drafts/{draftId:guid}/revisions", HandleListDraftRevisions)
            .WithDisplayName("List Studio Draft Revisions")
            .WithSummary("Lists retained Studio draft revision summaries in descending generation order.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/drafts/{draftId:guid}/revisions/{generation:long}", HandleGetDraftRevision)
            .WithDisplayName("Get Studio Draft Revision")
            .WithSummary("Returns one retained Studio draft revision envelope.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapPost("/drafts/{draftId:guid}/revisions/{generation:long}/restore", HandleRestoreDraftRevision)
            .WithDisplayName("Restore Studio Draft Revision")
            .WithSummary("Restores a retained Studio draft revision through the canonical mutation runtime.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }));
    }

    private static async Task<IResult> HandleListDraftRevisions(
        Guid draftId,
        [AsParameters] StudioDraftRevisionListParameters parameters)
    {
        var context = parameters.Context;
        if (parameters.BeforeGeneration is <= 0)
        {
            return BadRequest(context, "beforeGeneration must be a positive integer.");
        }

        try
        {
            var (draft, failure) = await LoadAuthorizedDraftAsync(
                draftId, StudioAuthorizationOperation.ReadDraft, parameters.ToAuthContext()).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            var items = await parameters.Service.ListDraftRevisionsAsync(
                new StudioDraftRevisionQuery(draftId, ClampListLimit(parameters.Limit ?? 25), parameters.BeforeGeneration),
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(
                ApiResponse<StudioDraftRevisionListResponse>.CreateSuccess(new StudioDraftRevisionListResponse
                {
                    DraftId = draft!.DraftId,
                    CurrentGeneration = draft.Generation,
                    Items = items,
                }),
                StudioApiJsonContext.Default.ApiResponseStudioDraftRevisionListResponse);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StudioEndpointsLog.EndpointFailed(parameters.Logger, "draft.revision.list", ex);
            return ServerError(context, "Studio package draft revisions could not be listed.");
        }
    }

    private static async Task<IResult> HandleGetDraftRevision(
        Guid draftId,
        long generation,
        [AsParameters] StudioDraftRevisionReadParameters parameters)
    {
        var context = parameters.Context;
        if (generation < 1)
        {
            return BadRequest(context, "generation must be a positive integer.");
        }

        try
        {
            var (_, failure) = await LoadAuthorizedDraftAsync(
                draftId, StudioAuthorizationOperation.ReadDraft, parameters.ToAuthContext()).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            var revision = await parameters.Service.GetDraftRevisionAsync(draftId, generation, context.RequestAborted)
                .ConfigureAwait(false);
            return revision is null
                ? NotFound(context, "Studio package draft revision was not found.")
                : Results.Json(
                    ApiResponse<StudioDraftRevision>.CreateSuccess(revision),
                    StudioApiJsonContext.Default.ApiResponseStudioDraftRevision);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StudioEndpointsLog.EndpointFailed(parameters.Logger, "draft.revision.get", ex);
            return ServerError(context, "Studio package draft revision could not be loaded.");
        }
    }

    private static async Task<IResult> HandleRestoreDraftRevision(
        Guid draftId,
        long generation,
        [AsParameters] StudioDraftRevisionRestoreParameters parameters)
    {
        var context = parameters.Context;
        if (generation < 1)
        {
            return BadRequest(context, "generation must be a positive integer.");
        }

        if (!TryValidateRequest(parameters.Request, out var validationError))
        {
            return BadRequest(context, validationError);
        }

        try
        {
            return await ExecuteRestoreDraftRevisionAsync(draftId, generation, parameters).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return MapRestoreException(context, parameters.Logger, ex);
        }
    }

    private static IResult MapRestoreException(
        HttpContext context,
        ILogger<StudioPackageEndpointsMarker> logger,
        Exception ex) => ex switch
    {
        CapabilityUnavailableException unavailable => CapabilityUnavailable(context, unavailable),
        ArgumentException argument => BadRequest(context, argument.Message),
        KeyNotFoundException missing => NotFound(context, missing.Message),
        InvalidOperationException conflict => Conflict(context, conflict.Message),
        _ => LogAndReturnServerError(context, logger, ex),
    };

    private static IResult LogAndReturnServerError(
        HttpContext context,
        ILogger<StudioPackageEndpointsMarker> logger,
        Exception ex)
    {
        StudioEndpointsLog.EndpointFailed(logger, "draft.revision.restore", ex);
        return ServerError(context, "Studio package draft revision could not be restored.");
    }

    private static async Task<IResult> ExecuteRestoreDraftRevisionAsync(
        Guid draftId,
        long generation,
        StudioDraftRevisionRestoreParameters parameters)
    {
        var context = parameters.Context;
        var (_, failure) = await LoadAuthorizedDraftAsync(
            draftId, StudioAuthorizationOperation.UpdateDraft, parameters.ToAuthContext()).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var actor = parameters.Authorization.ResolveCallerId(context.User);
        var mutationRuntime = parameters.MutationRuntime;
        var receipt = await mutationRuntime.RestoreRevisionAsync(
            new RestoreStudioDraftRevisionCommand
            {
                DraftId = draftId,
                TargetGeneration = generation,
                ExpectedGeneration = parameters.Request.ExpectedGeneration,
                ActorId = actor,
            },
            BuildMutationContext(context, actor),
            context.RequestAborted).ConfigureAwait(false);
        SetOperationHeaders(context, receipt.Operation);
        if (receipt.Operation.Status != OperationHandleStatus.Completed)
        {
            return MutationDecision(context, receipt.Operation);
        }

        var restored = receipt.Value
            ?? throw new InvalidOperationException("Completed Studio draft revision restore has no durable result projection.");
        StudioEndpointsLog.DraftUpdated(parameters.Logger, restored.DraftId, restored.Generation);
        return Results.Json(
            ApiResponse<StudioPackageDraft>.CreateSuccess(restored),
            StudioApiJsonContext.Default.ApiResponseStudioPackageDraft);
    }

    private static async Task<(StudioPackageDraft? Draft, IResult? Failure)> LoadAuthorizedDraftAsync(
        Guid draftId,
        StudioAuthorizationOperation operation,
        StudioDraftRevisionAuthContext auth)
    {
        var existing = await auth.Service.GetDraftAsync(draftId, auth.Context.RequestAborted).ConfigureAwait(false);
        if (existing is null)
        {
            var notFound = await NotFoundAfterAuthorizationAsync(
                auth.Authorization, auth.Context, operation,
                resourceType: "studio-package-draft", resourceId: draftId.ToString("D"),
                "Studio package draft was not found.").ConfigureAwait(false);
            return (null, notFound);
        }

        var authResult = await EnsureAuthorizedAsync(
            auth.Authorization, auth.Context, operation, existing.OwnerId, existing.TenantId,
            resourceType: "studio-package-draft", resourceId: draftId.ToString("D")).ConfigureAwait(false);
        return authResult is not null ? (null, authResult) : (existing, null);
    }

    internal readonly record struct StudioDraftRevisionAuthContext(
        IStudioPackageLifecycleService Service,
        StudioEndpointAuthorization Authorization,
        HttpContext Context);
}

internal sealed class StudioDraftRevisionListParameters
{
    [FromServices]
    public required IStudioPackageLifecycleService Service { get; init; }

    [FromServices]
    public required StudioEndpointAuthorization Authorization { get; init; }

    [FromServices]
    public required ILogger<StudioPackageEndpoints.StudioPackageEndpointsMarker> Logger { get; init; }

    public required HttpContext Context { get; init; }

    [FromQuery]
    public long? BeforeGeneration { get; init; }

    [FromQuery]
    public int? Limit { get; init; }

    public StudioPackageEndpoints.StudioDraftRevisionAuthContext ToAuthContext() => new(Service, Authorization, Context);
}

internal sealed class StudioDraftRevisionReadParameters
{
    [FromServices]
    public required IStudioPackageLifecycleService Service { get; init; }

    [FromServices]
    public required StudioEndpointAuthorization Authorization { get; init; }

    [FromServices]
    public required ILogger<StudioPackageEndpoints.StudioPackageEndpointsMarker> Logger { get; init; }

    public required HttpContext Context { get; init; }

    public StudioPackageEndpoints.StudioDraftRevisionAuthContext ToAuthContext() => new(Service, Authorization, Context);
}

internal sealed class StudioDraftRevisionRestoreParameters
{
    [FromBody]
    public required RestoreStudioDraftRevisionRequest Request { get; init; }

    [FromServices]
    public required IStudioPackageLifecycleService Service { get; init; }

    [FromServices]
    public required IStudioDraftMutationRuntime MutationRuntime { get; init; }

    [FromServices]
    public required StudioEndpointAuthorization Authorization { get; init; }

    [FromServices]
    public required ILogger<StudioPackageEndpoints.StudioPackageEndpointsMarker> Logger { get; init; }

    public required HttpContext Context { get; init; }

    public StudioPackageEndpoints.StudioDraftRevisionAuthContext ToAuthContext() => new(Service, Authorization, Context);
}

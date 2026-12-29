// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Assets;

namespace Honua.Server.Features.Tasks;

internal sealed record WorkTaskCreateSupport(
    WorkTaskFormBinding FormBinding,
    IConfigurationGenerationSource Generation,
    WorkTaskRequestPhotoPolicy RequestPhotos);

internal sealed class WorkTaskService(
    IWorkTaskStore store,
    WorkTaskLocator locator,
    WorkTaskCreateSupport support)
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 500;
    private const int MaxTitleLength = 300;
    private const int MaxPriorityLength = 40;

    public async Task<IResult> ListAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var access = await WorkTaskAccess.RequireListAsync(context, query["serviceId"].ToString()).ConfigureAwait(false);
        if (access.Grant.Denied is { } denied)
        {
            return denied;
        }

        var status = Optional(query["status"]);
        if (status is not null && !WorkTaskStatus.All.Contains(status, StringComparer.Ordinal))
        {
            return AssetCommandHttp.Rejected(context, "status", $"status must be one of: {string.Join(", ", WorkTaskStatus.All)}.");
        }

        if (Cursor(query["cursor"]) is not long after)
        {
            return AssetCommandHttp.Rejected(context, "cursor", "cursor is not valid.");
        }

        var result = await store.ListAsync(
            new WorkTaskQuery
            {
                ServiceId = access.Grant.ServiceId,
                AllowedLayerIds = access.AllowedLayerIds,
                IncludeAssetless = access.IncludeAssetless,
                Status = status,
                Assignee = Optional(query["assignee"]),
                Type = Optional(query["type"]),
                AfterObjectId = after,
                Limit = Limit(query["limit"]),
            },
            context.RequestAborted).ConfigureAwait(false);
        var visible = await FilterVisibleTasksAsync(context, result.Items).ConfigureAwait(false);
        AssetCommandHttp.ApplyNoStore(context.Response);
        return Results.Json(
            result with { Items = visible },
            AssetsJsonContext.Default.WorkTaskListResult);
    }

    private static async Task<List<WorkTask>> FilterVisibleTasksAsync(HttpContext context, IReadOnlyList<WorkTask> items)
    {
        var actor = AssetCommandHttp.ResolveTaskActor(context);
        var visible = new List<WorkTask>(items.Count);
        foreach (var task in items)
        {
            if (await WorkTaskAccess.IsAssetVisibleAsync(context, task).ConfigureAwait(false))
            {
                visible.Add(WithPermittedActions(task, actor));
            }
        }

        return visible;
    }

    public async Task<IResult> GetAsync(HttpContext context, Guid taskId)
    {
        var task = await FindVisibleAsync(context, taskId).ConfigureAwait(false);
        if (task is null)
        {
            return NotFound(context);
        }

        var actor = AssetCommandHttp.ResolveTaskActor(context);
        AssetCommandHttp.ApplyNoStore(context.Response);
        return Results.Json(WithPermittedActions(task, actor), AssetsJsonContext.Default.WorkTask);
    }

    public async Task<IResult> HistoryAsync(HttpContext context, Guid taskId)
    {
        if (await FindVisibleAsync(context, taskId).ConfigureAwait(false) is null)
        {
            return NotFound(context);
        }

        var query = context.Request.Query;
        if (Cursor(query["cursor"]) is not long after)
        {
            return AssetCommandHttp.Rejected(context, "cursor", "cursor is not valid.");
        }

        var history = await store.ListHistoryAsync(new WorkTaskHistoryQuery(taskId, after, Limit(query["limit"])), context.RequestAborted)
            .ConfigureAwait(false);
        AssetCommandHttp.ApplyNoStore(context.Response);
        return Results.Json(history, AssetsJsonContext.Default.WorkTaskHistoryResult);
    }

    public async Task<IResult> CreateAsync(HttpContext context)
    {
        var body = await AssetCommandHttp.ReadAsync(context, AssetsJsonContext.Default.WorkTaskCreateRequest).ConfigureAwait(false);
        if (body is not { CommandId: Guid commandId, TaskId: Guid taskId } || commandId == Guid.Empty || taskId == Guid.Empty)
        {
            return AssetCommandHttp.Rejected(context, "commandId", "A JSON body with non-empty commandId and a client-generated taskId is required.");
        }

        var configurationGeneration = await support.Generation.GetGenerationAsync(context.RequestAborted).ConfigureAwait(false);
        var grant = await WorkTaskAccess.RequireAsync(context, body.ServiceId, body.ProfileId).ConfigureAwait(false);
        if (grant.Denied is { } denied)
        {
            return denied;
        }

        var request = body with { ServiceId = grant.ServiceId };
        var actor = AssetCommandHttp.ResolveTaskActor(context);
        if (!MayCreate(request, actor))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status403Forbidden, "Only planners may create assigned or non-request tasks.");
        }

        var command = AssetCommandHttp.CreateCommand(
            context,
            new CommandSubject(commandId, grant.ServiceId, (WorkTaskAction.Create, taskId)),
            (request, AssetsJsonContext.Default.WorkTaskCreateRequest));
        return await ExecuteCreateAsync(context, (request, actor, command, configurationGeneration), grant).ConfigureAwait(false);
    }

    private async Task<IResult> ExecuteCreateAsync(
        HttpContext context,
        (WorkTaskCreateRequest Request, WorkTaskActor Actor, AssetCommand Command, long ConfigurationGeneration) creation,
        AssetServiceGrant grant)
    {
        if (await store.FindReceiptAsync(creation.Command, context.RequestAborted).ConfigureAwait(false) is { } replay)
        {
            return AssetCommandHttp.ToResult(context, replay, StatusCodes.Status201Created);
        }

        var result = await CreateValidatedAsync(context, creation, grant).ConfigureAwait(false);
        if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status400BadRequest } &&
            await store.FindReceiptAsync(creation.Command, context.RequestAborted).ConfigureAwait(false) is { } committed)
        {
            return AssetCommandHttp.ToResult(context, committed, StatusCodes.Status201Created);
        }

        return result;
    }

    private async Task<IResult> CreateValidatedAsync(
        HttpContext context,
        (WorkTaskCreateRequest Request, WorkTaskActor Actor, AssetCommand Command, long ConfigurationGeneration) creation,
        AssetServiceGrant grant)
    {
        var (request, actor, command, configurationGeneration) = creation;
        if (ValidateCreate(request) is { } invalid)
        {
            return AssetCommandHttp.Rejected(context, [invalid]);
        }

        if (support.RequestPhotos.ValidateCreatePhotoIds(request) is { } photoError)
        {
            return AssetCommandHttp.Rejected(context, [photoError]);
        }

        var location = await locator.LocateAsync(request, (context.User, grant.Snapshot!), context.RequestAborted).ConfigureAwait(false);
        var (form, formError) = await support.FormBinding.PinAsync(request, (grant.Service!, context), context.RequestAborted).ConfigureAwait(false);
        AssetFieldError[] errors = [.. new[] { location.Error, formError }.OfType<AssetFieldError>()];
        if (errors.Length > 0)
        {
            return AssetCommandHttp.Rejected(context, errors);
        }

        var photoIds = request.RequestPhotoIds ?? [];
        var draft = new WorkTaskDraft(NewTask(request, new WorkTaskPlacement(location, form!), actor), location.Wkb!, location.Srid)
        {
            RequestPhotoIds = photoIds,
            ConfigurationGeneration = photoIds.Length > 0 ? configurationGeneration : null,
        };
        var result = await store.CreateAsync(draft, command, context.RequestAborted).ConfigureAwait(false);
        return AssetCommandHttp.ToResult(context, result, StatusCodes.Status201Created);
    }

    public async Task<IResult> TransitionAsync(HttpContext context, Guid taskId)
    {
        var request = await AssetCommandHttp.ReadAsync(context, AssetsJsonContext.Default.WorkTaskTransitionRequest).ConfigureAwait(false);
        if (request is not { CommandId: Guid commandId, ExpectedVersion: long } || commandId == Guid.Empty)
        {
            return AssetCommandHttp.Rejected(context, "expectedVersion", "A JSON body with non-empty commandId and expectedVersion is required.");
        }

        if (await FindVisibleAsync(context, taskId).ConfigureAwait(false) is not { } task)
        {
            return NotFound(context);
        }

        var actor = AssetCommandHttp.ResolveTaskActor(context);
        var normalized = request with { Reason = Optional(request.Reason) };
        var command = AssetCommandHttp.CreateCommand(
            context,
            new CommandSubject(commandId, task.ServiceId, (normalized.Action ?? string.Empty, taskId)),
            (normalized, AssetsJsonContext.Default.WorkTaskTransitionRequest));
        var result = await store.TransitionAsync(new WorkTaskTransitionCommand { TaskId = taskId, Request = normalized, Actor = actor, Command = command }, context.RequestAborted).ConfigureAwait(false);
        return AssetCommandHttp.ToResult(context, result, StatusCodes.Status200OK);
    }

    private static WorkTask NewTask(WorkTaskCreateRequest request, WorkTaskPlacement placement, WorkTaskActor actor)
    {
        var assignee = Optional(request.Assignee);
        return new WorkTask
        {
            TaskId = request.TaskId!.Value,
            ServiceId = request.ServiceId!,
            Type = request.Type!,
            Status = assignee is null ? WorkTaskStatus.Unassigned : WorkTaskStatus.Assigned,
            Version = 1,
            ProfileId = request.ProfileId,
            AssetId = placement.Location.AssetId,
            GeometrySource = placement.Location.Source!,
            Title = request.Title!.Trim(),
            Notes = request.Notes,
            Assignee = assignee,
            Priority = Optional(request.Priority),
            DueAt = request.DueAt,
            Form = placement.Form,
            CreatedBy = actor.Id,
        };
    }

    // Crew may report new work; planning it (type, assignee) stays with planners.
    private static bool MayCreate(WorkTaskCreateRequest request, WorkTaskActor actor)
        => actor.IsPlanner || (request.Type == WorkTaskType.Request && Optional(request.Assignee) is null);

    private static AssetFieldError? ValidateCreate(WorkTaskCreateRequest request)
    {
        if (!WorkTaskType.All.Contains(request.Type ?? string.Empty, StringComparer.Ordinal))
        {
            return new AssetFieldError("type", $"type must be one of: {string.Join(", ", WorkTaskType.All)}.");
        }

        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > MaxTitleLength)
        {
            return new AssetFieldError("title", $"title is required and at most {MaxTitleLength} characters.");
        }

        if (request.Priority is { Length: > MaxPriorityLength })
        {
            return new AssetFieldError("priority", $"priority is at most {MaxPriorityLength} characters.");
        }

        if (request.Type == WorkTaskType.Inspection && string.IsNullOrWhiteSpace(request.AssetId))
        {
            return new AssetFieldError("assetId", "An inspection task needs an asset.");
        }

        if (request.Notes is not null && request.Type != WorkTaskType.Request)
        {
            return new AssetFieldError("notes", "Only request tasks accept notes at creation.");
        }

        return WorkTaskNotes.Validate(request.Notes);
    }

    // Tasks of a service or RLS-filtered asset the caller cannot access are reported as missing, never as forbidden.
    private async Task<WorkTask?> FindVisibleAsync(HttpContext context, Guid taskId)
    {
        var task = await store.GetAsync(taskId, context.RequestAborted).ConfigureAwait(false);
        if (task is null
            || (await WorkTaskAccess.RequireAsync(context, task.ServiceId, task.ProfileId).ConfigureAwait(false)).Denied is not null
            || !await WorkTaskAccess.IsAssetVisibleAsync(context, task).ConfigureAwait(false))
        {
            return null;
        }

        return task;
    }

    private static WorkTask WithPermittedActions(WorkTask task, WorkTaskActor actor)
        => task with { PermittedActions = WorkTaskStateMachine.PermittedActions(task, actor) };

    private static long? Cursor(string? value)
        => string.IsNullOrEmpty(value) ? 0 : long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var cursor) ? cursor : null;

    private static int Limit(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) ? Math.Clamp(limit, 1, MaxLimit) : DefaultLimit;

    private static IResult NotFound(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "The task was not found.");

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal sealed record WorkTaskPlacement(WorkTaskLocation Location, WorkTaskFormReference Form);

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Console.Models;
using Honua.Server.Features.Console.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Console;

internal static class ConsoleContentEndpoints
{
    private const int DefaultProvenanceDepth = 5;

    // The page size is capped so an admin request cannot take an unbounded page.
    private const int MaxListLimit = 1_000;
    private const int MaxTagCount = 50;
    private const int MaxTagLength = 128;

    internal sealed class ConsoleContentEndpointsLog;

    public static void MapConsoleContentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/console/content")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Console")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/", HandleList)
            .WithDisplayName("List Console Content Items")
            .WithSummary("Lists Console content items with cursor-based pagination and optional filters (type, visibility, owner, namespace).")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapPost("/", HandleCreate)
            .WithDisplayName("Create Console Content Item")
            .WithSummary("Creates a new Console content item. Returns the stored item with computed actions for the requesting principal.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .AddAgentApprovalFilter(AgentApprovalFilter.ContentVisibility);

        group.MapGet("/search", HandleSearch)
            .WithDisplayName("Search Console Content Items")
            .WithSummary("Searches content items by free-form term. Returns the same shape as the list endpoint.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/{id}", HandleGet)
            .WithDisplayName("Get Console Content Item")
            .WithSummary("Returns a content item by id, including provenance and computed actions.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapPut("/{id}", HandleUpdate)
            .WithDisplayName("Replace Console Content Item")
            .WithSummary("Full replacement update; honours optimistic concurrency via If-Match (412 when stale) or the generation field (409 when stale).")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Put }))
            .AddAgentApprovalFilter(AgentApprovalFilter.ContentVisibility);

        group.MapPatch("/{id}", HandlePatch)
            .WithDisplayName("Patch Console Content Item")
            .WithSummary("Partial update for displayable fields (title, description, tags, labels, visibility). Advances the generation; If-Match is answered with 412 when stale.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Patch }))
            .AddAgentApprovalFilter(AgentApprovalFilter.ContentVisibility);

        group.MapDelete("/{id}", HandleDelete)
            .WithDisplayName("Delete Console Content Item")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Delete }));

        group.MapGet("/{id}/provenance", HandleGetProvenance)
            .WithDisplayName("Get Console Content Item Provenance Chain")
            .WithSummary("Resolves the transitive provenance chain anchored on the supplied item id, capped by the depth parameter (default 5).")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));
    }

    internal sealed class ConsoleContentListRequest
    {
        [FromServices]
        public required ProjectedConsoleContentStore Store { get; init; }

        [FromServices]
        public required IConsoleActionEvaluator Evaluator { get; init; }

        [FromServices]
        public required ILogger<ConsoleContentEndpointsLog> Logger { get; init; }

        public required HttpContext Context { get; init; }

        [FromQuery]
        public string? ItemType { get; init; }

        [FromQuery]
        public string? Visibility { get; init; }

        [FromQuery]
        public string? Owner { get; init; }

        [FromQuery(Name = "namespace")]
        public string? Namespace { get; init; }

        [FromQuery]
        public string? Cursor { get; init; }

        [FromQuery]
        public int? Limit { get; init; }

        [FromQuery]
        public string? Q { get; init; }

        [FromQuery]
        public string? Tag { get; init; }

        [FromQuery]
        public string? Sort { get; init; }
    }

    internal sealed class ConsoleContentSearchRequest
    {
        [FromServices]
        public required ProjectedConsoleContentStore Store { get; init; }

        [FromServices]
        public required IConsoleActionEvaluator Evaluator { get; init; }

        [FromServices]
        public required ILogger<ConsoleContentEndpointsLog> Logger { get; init; }

        public required HttpContext Context { get; init; }

        [FromQuery]
        public string? Q { get; init; }

        [FromQuery]
        public int? Limit { get; init; }

        [FromQuery]
        public string? Cursor { get; init; }

        [FromQuery]
        public string? Tag { get; init; }

        [FromQuery]
        public string? Sort { get; init; }
    }

    private static async Task<Results<Ok<ApiResponse<ConsoleContentListResponse>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>> HandleList(
        [AsParameters] ConsoleContentListRequest request)
    {
        try
        {
            var (query, validationError) = BuildListQuery(request);
            if (query is null)
                return TypedResults.BadRequest(ApiResponse<object>.Failure(validationError!));
            var result = await request.Store.ListAsync(query, request.Context.RequestAborted).ConfigureAwait(false);
            var items = await ConsoleContentMapper.WithComputedActionsAsync(result.Items, request.Evaluator, request.Context.User, request.Context.RequestAborted).ConfigureAwait(false);
            ConsoleEndpointsLog.ContentItemsListed(request.Logger, items.Count, result.Total);
            return TypedResults.Ok(ApiResponse<ConsoleContentListResponse>.CreateSuccess(new ConsoleContentListResponse
            {
                Items = items,
                Total = result.Total,
                NextCursor = result.NextCursor,
                TypeCounts = result.TypeCounts,
            }));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic 500 problem.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(request.Logger, "content.list", ex);
            return TypedResults.Problem(
                title: "Console content listing failed",
                detail: "An internal error occurred while listing Console content items.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static (ConsoleContentQuery? Query, string? Error) BuildListQuery(ConsoleContentListRequest request)
    {
        if (!TryParseItemTypeList(request.ItemType, out var itemTypes, out var itemTypeError))
        {
            return (null, $"Invalid itemType filter: {itemTypeError}");
        }
        if (!TryParseVisibilityList(request.Visibility, out var visibilities, out var visibilityError))
        {
            return (null, $"Invalid visibility filter: {visibilityError}");
        }
        if (ConsoleContentSelection.ParseSort(request.Sort) is not { } parsedSort)
        {
            return (null, $"Invalid sort value '{request.Sort}'. Allowed values: {ConsoleContentSelection.AllowedSortValues}.");
        }
        if (!ConsoleContentSelection.IsValidCursor(request.Cursor, parsedSort))
        {
            return (null, "Invalid cursor: pass the nextCursor value from the previous page for the same sort order.");
        }

        return (new ConsoleContentQuery
        {
            ItemTypes = itemTypes,
            Visibilities = visibilities,
            OwnerId = string.IsNullOrWhiteSpace(request.Owner) ? null : request.Owner,
            Namespace = string.IsNullOrWhiteSpace(request.Namespace) ? null : request.Namespace,
            Tag = string.IsNullOrWhiteSpace(request.Tag) ? null : request.Tag,
            Sort = parsedSort,
            Cursor = request.Cursor,
            Limit = Math.Min(request.Limit ?? 25, MaxListLimit),
            SearchTerm = string.IsNullOrWhiteSpace(request.Q) ? null : request.Q,
        }, null);
    }

    private static Task<Results<Ok<ApiResponse<ConsoleContentListResponse>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>> HandleSearch(
        [AsParameters] ConsoleContentSearchRequest request)
        => HandleList(new ConsoleContentListRequest
        {
            Store = request.Store,
            Evaluator = request.Evaluator,
            Logger = request.Logger,
            Context = request.Context,
            Cursor = request.Cursor,
            Limit = request.Limit,
            Q = request.Q,
            Tag = request.Tag,
            Sort = request.Sort,
        });

    private static async Task<Results<Ok<ApiResponse<ConsoleContentItem>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleGet(
        string id,
        [FromServices] ProjectedConsoleContentStore store,
        [FromServices] IConsoleActionEvaluator evaluator,
        [FromServices] ILogger<ConsoleContentEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            var item = await store.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
            if (item is null)
                return TypedResults.NotFound(ApiResponse<object>.Failure("Console content item not found."));

            var withActions = await ConsoleContentMapper.WithComputedActionsAsync(item, evaluator, context.User, context.RequestAborted).ConfigureAwait(false);
            ConsoleContentPreconditions.WriteETag(context, item);
            return TypedResults.Ok(ApiResponse<ConsoleContentItem>.CreateSuccess(withActions));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content get endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "content.get", ex);
            return TypedResults.Problem(
                title: "Console content retrieval failed",
                detail: "An internal error occurred while retrieving the Console content item.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Created<ApiResponse<ConsoleContentItem>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>> HandleCreate(
        CreateConsoleContentItemRequest request,
        [FromServices] ProjectedConsoleContentStore store,
        [FromServices] IConsoleActionEvaluator evaluator,
        [FromServices] ILogger<ConsoleContentEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            if (ConsoleRequestValidationHelpers.Validate(request) is { } validationError)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(validationError));
            }

            if (!TryValidateContractEnums(request.ItemType, request.Visibility, request.Lifecycle, request.OperationalState, out var enumError))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(enumError));
            }

            if (!TryValidateTeamScope(request.Visibility, request.TeamScopeId, out var teamScopeError))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(teamScopeError));
            }

            if (!TryValidateProvenance(request.Provenance, out var provenanceError))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(provenanceError));
            }

            if (ValidateTagsError(request.Tags) is { } tagsError)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(tagsError));
            }

            var item = ConsoleContentMapper.FromCreateRequest(request, context.User);
            var stored = await store.CreateAsync(item, context.RequestAborted).ConfigureAwait(false);
            var withActions = await ConsoleContentMapper.WithComputedActionsAsync(stored, evaluator, context.User, context.RequestAborted).ConfigureAwait(false);

            ConsoleEndpointsLog.ContentItemCreated(logger, stored.Id, stored.ItemType);
            ConsoleContentPreconditions.WriteETag(context, stored);
            return TypedResults.Created($"/api/v1/console/content/{stored.Id}", ApiResponse<ConsoleContentItem>.CreateSuccess(withActions));
        }
        catch (ConsoleContentIdConflictException conflict)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(conflict.Message));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content create endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "content.create", ex);
            return TypedResults.Problem(
                title: "Console content creation failed",
                detail: "An internal error occurred while creating the Console content item.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<ConsoleContentItem>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, Conflict<ApiResponse<object>>, ProblemHttpResult>> HandleUpdate(
        string id,
        UpdateConsoleContentItemRequest request,
        [FromServices] ProjectedConsoleContentStore store,
        [FromServices] IConsoleActionEvaluator evaluator,
        [FromServices] ILogger<ConsoleContentEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            if (FindUpdateRequestError(request) is { } requestError)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(requestError));
            }

            var existing = await store.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
            if (existing is null)
                return TypedResults.NotFound(ApiResponse<object>.Failure("Console content item not found."));

            if (request.ItemType != existing.ItemType)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure("itemType is immutable on update."));
            }

            if (ConsoleContentPreconditions.BindWrite(context.Request, existing) is not { } binding)
            {
                return ConsoleContentPreconditions.PreconditionFailed();
            }

            var expectedGeneration = binding.ExpectedGeneration;

            var projected = ConsoleContentMapper.FromUpdateRequest(id, request, existing, context.User);
            if (expectedGeneration is not null && projected.Generation is { } authorized && authorized != expectedGeneration)
            {
                return ConsoleContentPreconditions.PreconditionFailed();
            }

            projected = projected with { Generation = expectedGeneration ?? projected.Generation };

            ConsoleContentItem? updated;
            try
            {
                updated = await store.UpdateAsync(projected, context.RequestAborted).ConfigureAwait(false);
            }
            catch (ConsoleContentStaleGenerationException) when (expectedGeneration is not null)
            {
                return ConsoleContentPreconditions.PreconditionFailed();
            }
            catch (InvalidOperationException ioe)
            {
                return TypedResults.Conflict(ApiResponse<object>.Failure(ioe.Message));
            }
            if (updated is null)
                return TypedResults.NotFound(ApiResponse<object>.Failure("Console content item not found."));

            var withActions = await ConsoleContentMapper.WithComputedActionsAsync(updated, evaluator, context.User, context.RequestAborted).ConfigureAwait(false);
            ConsoleEndpointsLog.ContentItemUpdated(logger, updated.Id, updated.Generation);
            ConsoleContentPreconditions.WriteETag(context, updated);
            return TypedResults.Ok(ApiResponse<ConsoleContentItem>.CreateSuccess(withActions));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content update endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "content.update", ex);
            return TypedResults.Problem(
                title: "Console content update failed",
                detail: "An internal error occurred while updating the Console content item.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<ConsoleContentItem>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>> HandlePatch(
        string id,
        PatchConsoleContentItemRequest request,
        [FromServices] ProjectedConsoleContentStore store,
        [FromServices] IConsoleActionEvaluator evaluator,
        [FromServices] ILogger<ConsoleContentEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            if (ConsoleRequestValidationHelpers.Validate(request) is { } validationError)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(validationError));
            }

            if (request.Visibility.HasValue && !ConsoleEnumParser.IsDefined(request.Visibility.Value))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    $"visibility '{(int)request.Visibility.Value}' is not a defined Console visibility scope."));
            }

            if (ValidateTagsError(request.Tags) is { } tagsError)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(tagsError));
            }

            var stored = await store.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
            if (stored is null)
                return TypedResults.NotFound(ApiResponse<object>.Failure("Console content item not found."));

            if (RaisesVisibilityWithoutTeamScope(request, stored))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    "visibility 'team' requires a non-empty teamScopeId; use PUT to set the team scope before patching visibility."));
            }

            if (ConsoleContentPreconditions.BindWrite(context.Request, stored) is not { } binding)
            {
                return ConsoleContentPreconditions.PreconditionFailed();
            }

            var expectedGeneration = binding.ExpectedGeneration;

            var patch = ConsoleContentMapper.FromPatchRequest(request, context.User) with { ExpectedGeneration = expectedGeneration };
            ConsoleContentItem? updated;
            try
            {
                updated = await store.PatchAsync(id, patch, context.RequestAborted).ConfigureAwait(false);
            }
            catch (ConsoleContentStaleGenerationException)
            {
                return ConsoleContentPreconditions.PreconditionFailed();
            }
            catch (InvalidOperationException ioe)
            {
                // The store enforces the team-scope invariant and an authorized
                // owner atomically inside the write, so a concurrent change
                // after the pre-flight checks produces a contract-friendly 400
                // instead of a silently-broken stored state.
                return TypedResults.BadRequest(ApiResponse<object>.Failure(ioe.Message));
            }
            if (updated is null)
                return TypedResults.NotFound(ApiResponse<object>.Failure("Console content item not found."));

            var withActions = await ConsoleContentMapper.WithComputedActionsAsync(updated, evaluator, context.User, context.RequestAborted).ConfigureAwait(false);
            ConsoleEndpointsLog.ContentItemUpdated(logger, updated.Id, updated.Generation);
            ConsoleContentPreconditions.WriteETag(context, updated);
            return TypedResults.Ok(ApiResponse<ConsoleContentItem>.CreateSuccess(withActions));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content patch endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "content.patch", ex);
            return TypedResults.Problem(
                title: "Console content patch failed",
                detail: "An internal error occurred while patching the Console content item.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    // PATCH cannot raise visibility to team unless the stored item already has a team scope: the patch contract
    // excludes teamScopeId, so adjusting team scope requires a full PUT.
    private static bool RaisesVisibilityWithoutTeamScope(PatchConsoleContentItemRequest request, ConsoleContentItem stored)
        => request.Visibility == ConsoleVisibility.Team && string.IsNullOrWhiteSpace(stored.TeamScopeId);

    private static string? FindUpdateRequestError(UpdateConsoleContentItemRequest request)
    {
        if (ConsoleRequestValidationHelpers.Validate(request) is { } validationError)
        {
            return validationError;
        }

        if (!TryValidateContractEnums(request.ItemType, request.Visibility, request.Lifecycle, request.OperationalState, out var enumError))
        {
            return enumError;
        }

        if (!TryValidateTeamScope(request.Visibility, request.TeamScopeId, out var teamScopeError))
        {
            return teamScopeError;
        }

        if (ValidateTagsError(request.Tags) is { } tagsError)
        {
            return tagsError;
        }

        return TryValidateProvenance(request.Provenance, out var provenanceError) ? null : provenanceError;
    }

    internal static string? ValidateTagsError(IReadOnlyList<string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return null;
        }

        if (tags.Count > MaxTagCount)
        {
            return $"tags must contain at most {MaxTagCount} entries.";
        }

        for (var i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            if (string.IsNullOrWhiteSpace(tag))
            {
                return $"tags[{i}] must be a non-empty string.";
            }

            if (tag.Length > MaxTagLength)
            {
                return $"tags[{i}] must be at most {MaxTagLength} characters.";
            }

            if (tag.Any(char.IsControl))
            {
                return $"tags[{i}] must not contain control characters.";
            }
        }

        return null;
    }

    private static async Task<Results<Ok<ApiResponse<object>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleDelete(
        string id,
        [FromServices] ProjectedConsoleContentStore store,
        [FromServices] ILogger<ConsoleContentEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            var deleted = await DeleteBoundToIfMatchAsync(store, id, context).ConfigureAwait(false);
            if (!deleted)
                return TypedResults.NotFound(ApiResponse<object>.Failure("Console content item not found."));

            ConsoleEndpointsLog.ContentItemDeleted(logger, id);
            return TypedResults.Ok(ApiResponse<object>.SuccessWithMessage("Console content item deleted."));
        }
        catch (ConsoleContentStaleGenerationException)
        {
            return ConsoleContentPreconditions.PreconditionFailed();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content delete endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "content.delete", ex);
            return TypedResults.Problem(
                title: "Console content deletion failed",
                detail: "An internal error occurred while deleting the Console content item.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<bool> DeleteBoundToIfMatchAsync(ProjectedConsoleContentStore store, string id, HttpContext context)
    {
        var stored = await store.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
        var binding = stored is null ? ConsoleWriteBinding.Unbound : ConsoleContentPreconditions.BindWrite(context.Request, stored)
            ?? throw new ConsoleContentStaleGenerationException();
        return binding.ExpectedGeneration is { } expected
            ? await store.DeleteAsync(id, expected, context.RequestAborted).ConfigureAwait(false)
            : await store.DeleteAsync(id, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<Results<Ok<ApiResponse<ConsoleProvenanceChainResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleGetProvenance(
        string id,
        [FromServices] ProjectedConsoleContentStore store,
        [FromServices] IConsoleActionEvaluator evaluator,
        [FromServices] ILogger<ConsoleContentEndpointsLog> logger,
        HttpContext context,
        [FromQuery] int depth = DefaultProvenanceDepth)
    {
        try
        {
            var maxDepth = Math.Clamp(depth, 1, DefaultProvenanceDepth);
            var chain = await store.GetProvenanceChainAsync(id, maxDepth, context.RequestAborted).ConfigureAwait(false);
            if (chain.Count == 0)
                return TypedResults.NotFound(ApiResponse<object>.Failure("Console content item not found."));

            var chainWithActions = await ConsoleContentMapper.WithComputedActionsAsync(chain, evaluator, context.User, context.RequestAborted).ConfigureAwait(false);
            return TypedResults.Ok(ApiResponse<ConsoleProvenanceChainResponse>.CreateSuccess(new ConsoleProvenanceChainResponse
            {
                ItemId = id,
                Chain = chainWithActions,
                MaxDepth = maxDepth,
            }));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "content.provenance", ex);
            return TypedResults.Problem(
                title: "Console provenance lookup failed",
                detail: "An internal error occurred while resolving the provenance chain.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    // Numeric values of string enums are rejected because the default converter accepts integers.
    private static bool TryValidateContractEnums(
        ConsoleContentItemType itemType,
        ConsoleVisibility? visibility,
        Honua.Core.Features.Metadata.Domain.V2.MetadataV2LifecycleStatus? lifecycle,
        Honua.Core.Features.Metadata.Domain.V2.MetadataV2OperationalState? operationalState,
        out string error)
    {
        if (!ConsoleEnumParser.IsDefined(itemType))
        {
            error = $"itemType '{(int)itemType}' is not a defined Console content item type.";
            return false;
        }
        if (visibility.HasValue && !ConsoleEnumParser.IsDefined(visibility.Value))
        {
            error = $"visibility '{(int)visibility.Value}' is not a defined Console visibility scope.";
            return false;
        }
        if (lifecycle.HasValue && !ConsoleEnumParser.IsDefined(lifecycle.Value))
        {
            error = $"lifecycle '{(int)lifecycle.Value}' is not a defined Metadata v2 lifecycle status.";
            return false;
        }
        if (operationalState.HasValue && !ConsoleEnumParser.IsDefined(operationalState.Value))
        {
            error = $"operationalState '{(int)operationalState.Value}' is not a defined Metadata v2 operational state.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private static bool TryValidateTeamScope(ConsoleVisibility? visibility, string? teamScopeId, out string error)
    {
        if (visibility == ConsoleVisibility.Team && string.IsNullOrWhiteSpace(teamScopeId))
        {
            error = "visibility 'team' requires a non-empty teamScopeId.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    // Provenance entries with null or blank required fields are rejected so a later read does not throw.
    private static bool TryValidateProvenance(IReadOnlyList<ConsoleProvenanceRef>? provenance, out string error)
    {
        if (provenance is null || provenance.Count == 0)
        {
            error = string.Empty;
            return true;
        }

        for (var i = 0; i < provenance.Count; i++)
        {
            var reference = provenance[i];
            if (reference is null)
            {
                error = $"provenance[{i}] must not be null.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(reference.ItemId))
            {
                error = $"provenance[{i}].itemId must be a non-empty string.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(reference.Kind))
            {
                error = $"provenance[{i}].kind must be a non-empty string.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(reference.Rel))
            {
                error = $"provenance[{i}].rel must be a non-empty string.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private static bool TryParseItemTypeList(string? value, out IReadOnlyList<ConsoleContentItemType>? values, out string error)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            values = null;
            error = string.Empty;
            return true;
        }

        var parsed = new List<ConsoleContentItemType>();
        foreach (var raw in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ConsoleEnumParser.TryParse(raw, out ConsoleContentItemType member))
            {
                values = null;
                error = $"unknown value '{raw}'";
                return false;
            }
            parsed.Add(member);
        }
        values = parsed;
        error = string.Empty;
        return true;
    }

    private static bool TryParseVisibilityList(string? value, out IReadOnlyList<ConsoleVisibility>? values, out string error)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            values = null;
            error = string.Empty;
            return true;
        }

        var parsed = new List<ConsoleVisibility>();
        foreach (var raw in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ConsoleEnumParser.TryParse(raw, out ConsoleVisibility member))
            {
                values = null;
                error = $"unknown value '{raw}'";
                return false;
            }
            parsed.Add(member);
        }
        values = parsed;
        error = string.Empty;
        return true;
    }
}

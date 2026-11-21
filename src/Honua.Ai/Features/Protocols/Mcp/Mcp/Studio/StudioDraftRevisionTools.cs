// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Geoprocessing;

namespace Honua.Ai.Protocols.Mcp.Studio;

internal sealed class ListStudioDraftRevisionsTool(
    IGeoprocessingJobService jobService,
    ILogger<ListStudioDraftRevisionsTool> logger)
    : StudioDraftToolBase(jobService, logger), IMcpTool
{
    public const string ToolName = "honua_studio_list_draft_revisions";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "List Studio draft revisions",
        Description = "List retained prior generations of an authorized Studio draft, newest first. Follow nextBeforeGeneration for older revisions.",
        InputSchema = StudioDraftRevisionMcpSchemas.ListRevisionsArgumentSchema,
        OutputSchema = StudioDraftRevisionMcpSchemas.ListRevisionsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("List Studio draft revisions"),
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StudioListDraftRevisions");
        McpLog.ToolInvoked(Logger, ToolName, WorkflowFamily);

        var principal = await EnsureAuthorizedAsync(
            httpContext, OperatorOperation.Read, StudioAuthorizationOperation.ReadDraft, cancellationToken)
            .ConfigureAwait(false);
        var argument = McpToolHelpers.ParseArguments(
            arguments, StudioMcpJsonContext.Default.McpStudioListDraftRevisionsArgument);
        var draftId = GetStudioDraftTool.RequireDraftId(argument.DraftId);
        var limit = argument.Limit ?? 25;
        if (limit is < 1 or > 100 || argument.BeforeGeneration is < 1)
        {
            throw new GeoprocessingValidationException("limit must be 1-100 and beforeGeneration must be positive.");
        }

        var lifecycleService = RequireLifecycleService(httpContext);
        var draft = await RequireAuthorizedDraftAsync(
            httpContext, principal, lifecycleService, draftId,
            StudioAuthorizationOperation.ReadDraft, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);

        var revisions = await lifecycleService.ListDraftRevisionsAsync(
            new StudioDraftRevisionQuery(draftId, limit + 1, argument.BeforeGeneration), cancellationToken)
            .ConfigureAwait(false);
        var page = revisions.Take(limit).ToArray();
        var nextBefore = revisions.Count > limit ? page[^1].Generation : (long?)null;

        Audit(principal, ToolName, draftId, draft.Generation, draft.Generation);
        return McpToolHelpers.SuccessResult(
            new McpStudioDraftRevisionPage { DraftId = draftId, CurrentGeneration = draft.Generation, Revisions = page, NextBeforeGeneration = nextBefore },
            StudioMcpJsonContext.Default.McpStudioDraftRevisionPage);
    }
}

internal sealed class GetStudioDraftRevisionTool(
    IGeoprocessingJobService jobService,
    ILogger<GetStudioDraftRevisionTool> logger)
    : StudioDraftToolBase(jobService, logger), IMcpTool
{
    public const string ToolName = "honua_studio_get_draft_revision";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Get Studio draft revision",
        Description = "Read a retained prior generation envelope of an authorized Studio draft without mutating the draft.",
        InputSchema = StudioDraftRevisionMcpSchemas.GetRevisionArgumentSchema,
        OutputSchema = StudioDraftRevisionMcpSchemas.GetRevisionOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Get Studio draft revision"),
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StudioGetDraftRevision");
        McpLog.ToolInvoked(Logger, ToolName, WorkflowFamily);

        var principal = await EnsureAuthorizedAsync(
            httpContext, OperatorOperation.Read, StudioAuthorizationOperation.ReadDraft, cancellationToken)
            .ConfigureAwait(false);
        var argument = McpToolHelpers.ParseArguments(
            arguments, StudioMcpJsonContext.Default.McpStudioGetDraftRevisionArgument);
        var draftId = GetStudioDraftTool.RequireDraftId(argument.DraftId);
        if (argument.Generation is not { } generation || generation < 1)
        {
            throw new GeoprocessingValidationException("'generation' must be a positive integer.");
        }

        var lifecycleService = RequireLifecycleService(httpContext);
        var draft = await RequireAuthorizedDraftAsync(
            httpContext, principal, lifecycleService, draftId,
            StudioAuthorizationOperation.ReadDraft, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);

        var revision = await lifecycleService.GetDraftRevisionAsync(draftId, generation, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new GeoprocessingNotFoundException(
                $"Studio draft revision '{generation}' was not found for draft '{draftId:D}'.");

        Audit(principal, ToolName, draftId, draft.Generation, draft.Generation);
        return McpToolHelpers.SuccessResult(
            new McpStudioDraftRevisionOutput
            {
                DraftId = draftId,
                Generation = revision.Generation,
                Envelope = revision.Envelope,
                UpdatedBy = revision.UpdatedBy,
                UpdatedAt = revision.UpdatedAt,
            },
            StudioMcpJsonContext.Default.McpStudioDraftRevisionOutput);
    }
}

internal sealed class RestoreStudioDraftRevisionTool(
    IGeoprocessingJobService jobService,
    ILogger<RestoreStudioDraftRevisionTool> logger)
    : StudioDraftToolBase(jobService, logger), IMcpTool
{
    public const string ToolName = "honua_studio_restore_draft_revision";

    private const int MaxIdempotencyKeyLength = 200;

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Restore Studio draft revision",
        Description = "Restore a retained draft revision as a new audited generation through the durable mutation runtime. Requires expectedGeneration; preserves item, owner, tenant, workspace and lifecycle pointers.",
        InputSchema = StudioDraftRevisionMcpSchemas.RestoreRevisionArgumentSchema,
        OutputSchema = McpToolOutputSchemas.StudioDraftMutationOutputSchema,
        Annotations = McpToolAnnotationSets.Write("Restore Studio draft revision", destructive: false, idempotent: true),
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StudioRestoreDraftRevision");
        McpLog.ToolInvoked(Logger, ToolName, WorkflowFamily);

        var principal = await EnsureAuthorizedAsync(
            httpContext, OperatorOperation.Create, StudioAuthorizationOperation.UpdateDraft, cancellationToken)
            .ConfigureAwait(false);
        var (draftId, targetGeneration, expectedGeneration, idempotencyKey) = ParseRestoreArguments(httpContext, arguments);

        var lifecycleService = RequireLifecycleService(httpContext);
        var draft = await RequireAuthorizedDraftAsync(
            httpContext, principal, lifecycleService, draftId,
            StudioAuthorizationOperation.UpdateDraft, OperatorOperation.Create, cancellationToken)
            .ConfigureAwait(false);

        if (idempotencyKey is null)
        {
            RequireAuthorizedGeneration(draft, expectedGeneration);
        }

        var actorId = ActorIdFor(RequireAuthorizationService(httpContext), principal);
        var command = new RestoreStudioDraftRevisionCommand
        {
            DraftId = draftId, TargetGeneration = targetGeneration, ExpectedGeneration = expectedGeneration, ActorId = actorId,
        };
        var request = new RestoreRequest { HttpContext = httpContext, Principal = principal, Command = command, IdempotencyKey = idempotencyKey };
        var receipt = await ExecuteRestoreAsync(request, cancellationToken).ConfigureAwait(false);

        Audit(principal, ToolName, draftId, expectedGeneration, receipt.Value?.Generation);
        return McpToolHelpers.SuccessResult(
            McpStudioDraftMutationOutput.From(receipt),
            StudioMcpJsonContext.Default.McpStudioDraftMutationOutput);
    }

    private static async Task<StudioDraftMutationReceipt<StudioPackageDraft>> ExecuteRestoreAsync(
        RestoreRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var receipt = await RequireMutationRuntime(request.HttpContext)
                .RestoreRevisionAsync(request.Command, BuildMutationContext(request), cancellationToken)
                .ConfigureAwait(false);
            if (receipt.Operation.Status is not (OperationHandleStatus.Completed or OperationHandleStatus.RequiresApproval))
            {
                ThrowMutationOutcome(receipt.Operation);
            }

            return receipt;
        }
        catch (KeyNotFoundException ex)
        {
            throw new GeoprocessingNotFoundException(ex.Message);
        }
        catch (ArgumentException ex)
        {
            throw new GeoprocessingValidationException(ex.Message);
        }
        catch (Exception ex) when (IsStaleGenerationFailure(ex))
        {
            throw await BuildConflictExceptionAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new GeoprocessingPreconditionFailedException(ex.Message);
        }
    }

    private static bool IsStaleGenerationFailure(Exception ex) =>
        ex is InvalidOperationException or GeoprocessingPreconditionFailedException
        && string.Equals(ex.Message, "Stale draft generation; refresh and retry.", StringComparison.Ordinal);

    private static async Task<StudioDraftGenerationConflictException> BuildConflictExceptionAsync(
        RestoreRequest request,
        CancellationToken cancellationToken)
    {
        var current = await RequireAuthorizedDraftAsync(
            request.HttpContext, request.Principal, RequireLifecycleService(request.HttpContext),
            request.Command.DraftId, StudioAuthorizationOperation.UpdateDraft, OperatorOperation.Create, cancellationToken)
            .ConfigureAwait(false);
        return new StudioDraftGenerationConflictException(current.Generation);
    }

    private static (Guid DraftId, long TargetGeneration, long ExpectedGeneration, string? IdempotencyKey)
        ParseRestoreArguments(HttpContext httpContext, JsonElement? arguments)
    {
        var argument = McpToolHelpers.ParseArguments(
            arguments, StudioMcpJsonContext.Default.McpStudioRestoreDraftRevisionArgument);
        var draftId = GetStudioDraftTool.RequireDraftId(argument.DraftId);
        if (argument.TargetGeneration is not { } targetGeneration || targetGeneration < 1)
        {
            throw new GeoprocessingValidationException("'targetGeneration' must be a positive integer.");
        }

        if (argument.ExpectedGeneration is not { } expectedGeneration || expectedGeneration < 1)
        {
            throw new GeoprocessingValidationException("'expectedGeneration' must be a positive integer.");
        }

        var rawKey = string.IsNullOrWhiteSpace(argument.IdempotencyKey)
            ? httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
            : argument.IdempotencyKey;
        var idempotencyKey = string.IsNullOrWhiteSpace(rawKey) ? null : rawKey.Trim();
        if (idempotencyKey is { Length: > MaxIdempotencyKeyLength })
        {
            throw new GeoprocessingValidationException($"'idempotencyKey' must be at most {MaxIdempotencyKeyLength} characters.");
        }

        return (draftId, targetGeneration, expectedGeneration, idempotencyKey);
    }

    private static StudioDraftMutationContext BuildMutationContext(RestoreRequest request) => new()
    {
        PrincipalId = request.Command.ActorId,
        TenantId = request.HttpContext.RequestServices.GetService<ITenantContext>()?.TenantId,
        SchemaName = request.HttpContext.RequestServices.GetService<ISchemaContext>()?.CurrentSchema,
        CorrelationId = request.HttpContext.TraceIdentifier,
        IdempotencyKey = request.IdempotencyKey,
        IdempotencyRequestHash = request.IdempotencyKey is null ? null : RequestHash(request.Command),
        AuthorizationOutcome = "authorized",
        Roles = request.Principal.FindAll(ClaimTypes.Role).Select(static claim => claim.Value).ToArray(),
        ScopeGoverned = OperatorScopeCatalog.IsScopeGoverned(request.Principal),
        RecognizedScopes = OperatorScopeCatalog.CollectRecognizedScopes(request.Principal)
            .OrderBy(static scope => scope, StringComparer.Ordinal).ToArray(),
    };

    private static string RequestHash(RestoreStudioDraftRevisionCommand command)
    {
        var material = string.Join('|',
            command.DraftId.ToString("D"),
            command.TargetGeneration.ToString(CultureInfo.InvariantCulture),
            command.ExpectedGeneration.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private sealed record RestoreRequest
    {
        public required HttpContext HttpContext { get; init; }
        public required ClaimsPrincipal Principal { get; init; }
        public required RestoreStudioDraftRevisionCommand Command { get; init; }
        public string? IdempotencyKey { get; init; }
    }
}

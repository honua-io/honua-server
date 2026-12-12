// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Mrtr;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Services;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;

namespace Honua.Ai.Protocols.Mcp.Studio;

internal sealed class CreateStudioDraftTool : StudioDraftToolBase, IMcpTool
{
    public const string ToolName = "honua_studio_create_draft";

    private readonly ILogger<CreateStudioDraftTool> _typedLogger;

    public CreateStudioDraftTool(IGeoprocessingJobService jobService, ILogger<CreateStudioDraftTool> logger)
        : base(jobService, logger)
    {
        _typedLogger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ProposesChange;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Create Studio draft",
        Description = "Create a mutable Studio draft in the selected family. Its id and generation identify the composition for later edits. Pass its generation to honua_studio_update_draft and composition mutations. ownerId is admin-only; omit it for automatic caller ownership.",
        InputSchema = StudioMcpSchemas.CreateDraftArgumentSchema,
        OutputSchema = McpToolOutputSchemas.StudioDraftMutationOutputSchema,
        // Write tool: it authors a new draft. Not destructive; not idempotent
        // (a replay creates a second distinct draft/content item).
        Annotations = McpToolAnnotationSets.Write("Create Studio draft", destructive: false, idempotent: false)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StudioCreateDraft");
        McpLog.ToolInvoked(_typedLogger, ToolName, WorkflowFamily);

        var principal = await EnsureAuthorizedAsync(
                httpContext,
                OperatorOperation.Create,
                StudioAuthorizationOperation.CreateDraft,
                cancellationToken)
            .ConfigureAwait(false);
        var lifecycleService = RequireLifecycleService(httpContext);

        var argument = McpToolHelpers.ParseArguments(arguments, StudioMcpJsonContext.Default.McpStudioCreateDraftArgument);
        if (string.IsNullOrWhiteSpace(argument.PackageKey))
        {
            throw new GeoprocessingValidationException("'packageKey' is required.");
        }

        var envelope = NewEnvelope(
            lifecycleService, new StudioEnvelopeSpec(ParseFamily(argument.Family), argument.SchemaVersion, argument.Body));
        var receipt = await CreateDraftAsync(
            new StudioDraftCaller(httpContext, principal, ToolName),
            new StudioDraftCreation(argument.PackageKey, envelope)
            {
                ItemId = argument.ItemId,
                WorkspaceId = argument.WorkspaceId,
                OwnerId = argument.OwnerId,
                BaseVersionId = argument.BaseVersionId,
            },
            cancellationToken).ConfigureAwait(false);

        return McpToolHelpers.SuccessResult(
            McpStudioDraftMutationOutput.From(receipt),
            StudioMcpJsonContext.Default.McpStudioDraftMutationOutput);
    }
}

internal sealed class GetStudioDraftTool : StudioDraftToolBase, IMcpTool
{
    public const string ToolName = "honua_studio_get_draft";

    private readonly ILogger<GetStudioDraftTool> _typedLogger;

    public GetStudioDraftTool(IGeoprocessingJobService jobService, ILogger<GetStudioDraftTool> logger)
        : base(jobService, logger)
    {
        _typedLogger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Get Studio draft",
        Description = "Read a Studio draft and its current generation for the next optimistic edit.",
        InputSchema = StudioMcpSchemas.DraftIdArgumentSchema,
        OutputSchema = McpToolOutputSchemas.StudioDraftResultSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Get Studio draft")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StudioGetDraft");
        McpLog.ToolInvoked(_typedLogger, ToolName, WorkflowFamily);

        var principal = await EnsureAuthorizedAsync(
                httpContext,
                OperatorOperation.Read,
                StudioAuthorizationOperation.ReadDraft,
                cancellationToken)
            .ConfigureAwait(false);
        var lifecycleService = RequireLifecycleService(httpContext);

        var argument = McpToolHelpers.ParseArguments(arguments, StudioMcpJsonContext.Default.McpStudioDraftIdArgument);
        var draftId = RequireDraftId(argument.DraftId);
        var draft = await RequireAuthorizedDraftAsync(
            httpContext,
            principal,
            lifecycleService,
            draftId,
            StudioAuthorizationOperation.ReadDraft,
            OperatorOperation.Read,
            cancellationToken).ConfigureAwait(false);

        Audit(principal, ToolName, draft.DraftId, generationBefore: draft.Generation, generationAfter: draft.Generation);
        return McpToolHelpers.SuccessResult(draft, StudioJsonContext.Default.StudioPackageDraft);
    }

    internal static Guid RequireDraftId(Guid? draftId) => draftId
        ?? throw new GeoprocessingValidationException("'draftId' is required.");
}

// This updater never accepts publicationIntent, so a publish signal can only be recorded through the propose tool.
internal sealed class UpdateStudioDraftTool : StudioDraftToolBase, IMcpTool, IMcpInputRequiredTool
{
    public const string ToolName = "honua_studio_update_draft";

    private readonly ILogger<UpdateStudioDraftTool> _typedLogger;

    public UpdateStudioDraftTool(IGeoprocessingJobService jobService, ILogger<UpdateStudioDraftTool> logger)
        : base(jobService, logger)
    {
        _typedLogger = logger;
    }

    public string Name => ToolName;

    public bool Resumes(McpRequestStateKind kind) => kind == McpRequestStateKind.Approval;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ProposesChange;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Update Studio draft",
        Description = "Replace editable draft fields: packageKey, workspaceId, ownerId, schemaVersion, format, body. Use generation from honua_studio_get_draft or honua_studio_create_draft; stale values return failed_precondition: re-fetch before retry. ownerId is admin-only. For publicationIntent use honua_studio_propose_publication.",
        InputSchema = StudioMcpSchemas.UpdateDraftArgumentSchema,
        OutputSchema = McpToolOutputSchemas.StudioDraftOutputSchema,
        // Write tool: mutates existing state (not destructive of the item —
        // the draft is edited, not removed). Not idempotent: two calls with the
        // same generation are only both accepted if the first one changed
        // nothing observable to the second's precondition, which optimistic
        // concurrency does not guarantee in general.
        Annotations = McpToolAnnotationSets.Write("Update Studio draft", destructive: false, idempotent: false)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StudioUpdateDraft");
        McpLog.ToolInvoked(_typedLogger, ToolName, WorkflowFamily);

        var principal = await EnsureAuthorizedAsync(
                httpContext,
                OperatorOperation.Create,
                StudioAuthorizationOperation.UpdateDraft,
                cancellationToken)
            .ConfigureAwait(false);
        if (await TryResumeUpdateAsync(httpContext, principal, cancellationToken).ConfigureAwait(false) is { } resumed)
        {
            return resumed;
        }

        var lifecycleService = RequireLifecycleService(httpContext);

        var argument = McpToolHelpers.ParseArguments(arguments, StudioMcpJsonContext.Default.McpStudioUpdateDraftArgument);
        var draftId = GetStudioDraftTool.RequireDraftId(argument.DraftId);
        var generation = argument.Generation
            ?? throw new GeoprocessingValidationException("'generation' is required.");
        var existing = await RequireAuthorizedDraftAsync(
            httpContext,
            principal,
            lifecycleService,
            draftId,
            StudioAuthorizationOperation.UpdateDraft,
            OperatorOperation.Create,
            cancellationToken).ConfigureAwait(false);
        RequireAuthorizedGeneration(existing, generation);
        var schemaVersion = argument.SchemaVersion ?? existing.Envelope.SchemaVersion;
        var envelope = existing.Envelope with
        {
            SchemaVersion = schemaVersion,
            Format = argument.Format ?? existing.Envelope.Format,
            Body = argument.Body ?? existing.Envelope.Body,
        };

        var authorization = RequireAuthorizationService(httpContext);
        var actorId = ActorIdFor(authorization, principal);
        await EnsureOwnerAssignmentAuthorizedAsync(
            httpContext,
            authorization,
            principal,
            argument.OwnerId,
            StudioAuthorizationOperation.UpdateDraft,
            draftId.ToString("D"),
            OperatorOperation.Create).ConfigureAwait(false);
        // Draft metadata may be renamed before a body is composed. Validate document replacements
        // and format/schema changes, while retaining the existing metadata-only draft workflow.
        var documentChanged = argument.Body is not null
            || argument.Format is not null
            || !string.Equals(schemaVersion, existing.Envelope.SchemaVersion, StringComparison.Ordinal);
        if (documentChanged && StudioCompositionBodyEditor.CompositionEligibleFamilies.Contains(existing.Family))
        {
            var validation = RequireValidator(httpContext).Validate(envelope);
            if (validation.Status == StudioPackageValidationStatus.Invalid)
            {
                var diagnostic = validation.Diagnostics.Count > 0 ? validation.Diagnostics[0] : null;
                throw new GeoprocessingValidationException(diagnostic is null
                    ? "The composition body is invalid."
                    : $"{diagnostic.Code} at {diagnostic.Path}: {diagnostic.Message}");
            }
        }
        var updated = await ApplyUpdateAsync(
            httpContext,
            principal,
            draftId,
            new UpdateStudioPackageDraftCommand
            {
                PackageKey = argument.PackageKey ?? existing.PackageKey,
                WorkspaceId = argument.WorkspaceId ?? existing.WorkspaceId,
                OwnerId = argument.OwnerId ?? existing.OwnerId,
                Envelope = envelope,
                Generation = generation,
                ActorId = actorId,
            },
            cancellationToken).ConfigureAwait(false);

        if (updated.Draft is { } completed)
        {
            Audit(principal, ToolName, draftId, generationBefore: generation, generationAfter: completed.Generation);
        }
        return updated.ToMcpResult();
    }
}

// Validate does not persist or advance the generation, so a concurrent mutation keeps its expected generation.
internal sealed class ValidateStudioDraftTool : StudioDraftToolBase, IMcpTool
{
    public const string ToolName = "honua_studio_validate_draft";

    private readonly ILogger<ValidateStudioDraftTool> _typedLogger;

    public ValidateStudioDraftTool(IGeoprocessingJobService jobService, ILogger<ValidateStudioDraftTool> logger)
        : base(jobService, logger)
    {
        _typedLogger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Validate Studio draft",
        Description = "Read-only structural validation of the Studio draft envelope. Does not query sources, verify access, render, persist validation or change generation; safe between edits.",
        InputSchema = StudioMcpSchemas.DraftIdArgumentSchema,
        OutputSchema = McpToolOutputSchemas.StudioValidationOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Validate Studio draft")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StudioValidateDraft");
        McpLog.ToolInvoked(_typedLogger, ToolName, WorkflowFamily);

        var principal = await EnsureAuthorizedAsync(
                httpContext,
                OperatorOperation.Read,
                StudioAuthorizationOperation.ValidateDraft,
                cancellationToken)
            .ConfigureAwait(false);
        var lifecycleService = RequireLifecycleService(httpContext);

        var argument = McpToolHelpers.ParseArguments(arguments, StudioMcpJsonContext.Default.McpStudioDraftIdArgument);
        var draftId = GetStudioDraftTool.RequireDraftId(argument.DraftId);
        var draft = await RequireAuthorizedDraftAsync(
            httpContext,
            principal,
            lifecycleService,
            draftId,
            StudioAuthorizationOperation.ValidateDraft,
            OperatorOperation.Read,
            cancellationToken).ConfigureAwait(false);

        // Pure computation only — no UpdateDraftAsync/ValidateDraftAsync call,
        // so the draft's persisted generation is untouched.
        var validator = RequireValidator(httpContext);
        var validation = validator.Validate(draft.Envelope);

        Audit(principal, ToolName, draftId, generationBefore: draft.Generation, generationAfter: draft.Generation);
        return McpToolHelpers.SuccessResult(validation, StudioJsonContext.Default.StudioValidationSummary);
    }
}

// Preview does not call the method that persists a validation summary, so the read-only hint stays honest.
internal sealed class PreviewStudioDraftTool : StudioDraftToolBase, IMcpTool
{
    public const string ToolName = "honua_studio_preview_draft";

    private readonly ILogger<PreviewStudioDraftTool> _typedLogger;

    public PreviewStudioDraftTool(IGeoprocessingJobService jobService, ILogger<PreviewStudioDraftTool> logger)
        : base(jobService, logger)
    {
        _typedLogger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Preview Studio draft",
        Description = "Read-only preview planning for every Studio draft family. Does not query sources, render, persist validation or change generation. gp/etl/workflow plans submit no job; execution requires a separate call.",
        InputSchema = StudioMcpSchemas.DraftIdArgumentSchema,
        OutputSchema = McpToolOutputSchemas.StudioPreviewPlanOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Preview Studio draft")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StudioPreviewDraft");
        McpLog.ToolInvoked(_typedLogger, ToolName, WorkflowFamily);

        var principal = await EnsureAuthorizedAsync(
                httpContext,
                OperatorOperation.Read,
                StudioAuthorizationOperation.ValidateDraft,
                cancellationToken)
            .ConfigureAwait(false);
        var lifecycleService = RequireLifecycleService(httpContext);

        var argument = McpToolHelpers.ParseArguments(arguments, StudioMcpJsonContext.Default.McpStudioDraftIdArgument);
        var draftId = GetStudioDraftTool.RequireDraftId(argument.DraftId);
        var draft = await RequireAuthorizedDraftAsync(
            httpContext,
            principal,
            lifecycleService,
            draftId,
            StudioAuthorizationOperation.ValidateDraft,
            OperatorOperation.Read,
            cancellationToken).ConfigureAwait(false);

        // Pure computation only — mirrors StudioPackageLifecycleService.PreviewPlanAsync's
        // projection without calling it (that method persists via ValidateDraftAsync first).
        var validator = RequireValidator(httpContext);
        var validation = validator.Validate(draft.Envelope);
        var requiresJob = StudioPackageLifecycleService.RequiresBackgroundJob(draft.Family);
        var steps = requiresJob
            ? new[] { "validate-envelope", "plan-background-preview-job" }
            : new[] { "validate-envelope", "prepare-inline-preview" };
        var plan = new StudioPreviewPlan
        {
            DraftId = draft.DraftId,
            Family = draft.Family,
            Synchronous = !requiresJob,
            RequiresJob = requiresJob,
            Steps = steps,
            Validation = validation,
        };

        Audit(principal, ToolName, draftId, generationBefore: draft.Generation, generationAfter: draft.Generation);
        return McpToolHelpers.SuccessResult(plan, StudioJsonContext.Default.StudioPreviewPlan);
    }
}

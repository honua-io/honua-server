// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.ControlPlane.Executors;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Domain;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Console;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;
using Honua.Core.Features.MultiTenancy.Abstractions;
using CanonicalOperationExecutor = Honua.Core.Features.Operations.Abstractions.IOperationExecutor;

namespace Honua.Server.Features.Admin;

internal static partial class ProposalEndpoints
{
    public static void MapProposalEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/proposals")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Proposals");

        group.MapGet("/", HandleListProposals)
            .RequireAdminAuthorization()
            .WithDisplayName("List Operation Proposals")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<ProposalListResponse>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/{id}", HandleGetProposal)
            .RequireAdminAuthorization()
            .WithDisplayName("Get Operation Proposal")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<ProposalDetailResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/{id}/approve", HandleApproveProposal)
            .RequireAdminApproveAuthorization()
            .WithMetadata(AdminHumanApprovalEndpointMetadata.Approve)
            .WithDisplayName("Approve Operation Proposal")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<ProposalDetailResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/{id}/approval-review", HandleOpenApprovalReview)
            .RequireAdminApproveAuthorization()
            .WithMetadata(AdminHumanApprovalEndpointMetadata.Review)
            .WithDisplayName("Open Human Approval Review")
            .ExcludeFromDescription()
            .Produces<ProposalHumanReviewResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/{id}/reject", HandleRejectProposal)
            .RequireAdminApproveAuthorization()
            .WithDisplayName("Reject Operation Proposal")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<ProposalDetailResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static IResult ControlPlaneUnavailable(HttpContext context)
        => ProblemDetailsHelpers.CreateCapabilityUnavailableProblem(
            context,
            CapabilityUnavailableCodes.DurableControlPlaneDetail,
            CapabilityUnavailableCodes.SystemDatabaseDependency,
            CapabilityUnavailableCodes.SystemDatabaseRemediation,
            CapabilityUnavailableCodes.SystemDatabaseRemediationRef,
            CapabilityUnavailableCodes.ControlPlaneProposalsCapability);

    private static async Task<IResult> HandleListProposals(
        [FromQuery] string? status,
        [FromQuery] string? kind,
        [FromQuery] string? requestedBy,
        HttpContext context,
        [FromServices] IOperationProposalStore? proposalStore = null,
        [FromServices] ITenantContext? tenantContext = null)
    {
        if (!UnavailableOperationProposalStore.IsDurable(proposalStore))
        {
            return ControlPlaneUnavailable(context);
        }

        OperationClass? kindFilter = null;
        if (!string.IsNullOrWhiteSpace(kind) && Enum.TryParse<OperationClass>(kind, ignoreCase: true, out var parsedKind))
        {
            kindFilter = parsedKind;
        }

        var proposals = await proposalStore.ListActiveAsync(kindFilter, context.RequestAborted).ConfigureAwait(false);
        var filtered = proposals.Where(proposal =>
        {
            if (!OperationTenantAuthorization.CanAccess(context, proposal.TenantId)
                || (proposal.Evidence is not null
                    && !string.Equals(proposal.Evidence.TenantId, tenantContext?.TenantId, StringComparison.Ordinal)))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(status) &&
                !string.Equals(proposal.Status.ToString(), status, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(requestedBy) &&
                !string.Equals(proposal.RequestedBy, requestedBy, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        });

        var names = ProposalActorNames.For(context);
        var summaries = new List<ProposalSummaryResponse>();
        foreach (var listed in filtered)
        {
            var proposal = await SettleListedAsync(listed, context).ConfigureAwait(false);
            if (proposal.Status != listed.Status)
            {
                continue;
            }

            summaries.Add(await names.NameAsync(ToSummary(proposal), proposal).ConfigureAwait(false));
        }

        var response = new ProposalListResponse { Proposals = summaries };

        return Results.Json(response, ProposalJsonContext.Default.ProposalListResponse);
    }

    private static async Task<IResult> HandleGetProposal(
        string id,
        HttpContext context,
        [FromServices] IOperationProposalStore? proposalStore = null,
        [FromServices] ITenantContext? tenantContext = null,
        [FromServices] Honua.Core.Features.Operations.Abstractions.IOperationInstanceStore? instanceStore = null)
    {
        if (!UnavailableOperationProposalStore.IsDurable(proposalStore))
        {
            return ControlPlaneUnavailable(context);
        }

        var proposal = await proposalStore.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (proposal == null || !OperationTenantAuthorization.CanAccess(context, proposal.TenantId)
            || (proposal.Evidence is not null
                && !string.Equals(proposal.Evidence.TenantId, tenantContext?.TenantId, StringComparison.Ordinal)))
            return Results.NotFound();
        proposal = await SettleAsync(proposal, context).ConfigureAwait(false);
        var execution = instanceStore is not null && proposal.Audit.OperationInstanceId is { Length: > 0 } instanceId
            ? await instanceStore.GetAsync(instanceId, context.RequestAborted).ConfigureAwait(false)
            : null;
        var staleReason = await ReadStaleReasonAsync(proposal, context).ConfigureAwait(false);
        var detail = ToDetail(proposal, OperationProposalExecutionView.From(proposal, execution), staleReason);
        return Results.Json(await ProposalActorNames.For(context).NameAsync(detail, proposal).ConfigureAwait(false),
            ProposalJsonContext.Default.ProposalDetailResponse);
    }

    private static async Task<IResult> HandleApproveProposal(
        string id,
        [FromServices] IPermissionResolver permissionResolver,
        HttpContext context,
        [FromServices] IOperationGateway? gateway = null,
        [FromServices] IOperationProposalStore? proposalStore = null,
        [FromServices] IEnumerable<CanonicalOperationExecutor>? operationExecutors = null,
        [FromServices] ITenantContext? tenantContext = null)
    {
        if (gateway is null || !UnavailableOperationProposalStore.IsDurable(proposalStore))
        {
            return ControlPlaneUnavailable(context);
        }

        var actor = ConsolePrincipal.ResolveActorId(context.User);
        var denied = await EnsureApproverAsync(permissionResolver, proposalStore, id, actor, context)
            .ConfigureAwait(false);
        if (denied != null)
        {
            return denied;
        }

        var proposal = await proposalStore.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (proposal is null) return Results.NotFound();
        var transportDenial = await DenyNonHumanApprovalAsync(proposal, actor!, context).ConfigureAwait(false);
        if (transportDenial is not null) return transportDenial;
        var settled = await SettleAsync(proposal, context).ConfigureAwait(false);
        if (settled.Status != proposal.Status)
        {
            return Results.Problem(detail: settled.ResolutionReason, statusCode: StatusCodes.Status409Conflict);
        }

        var operationId = proposal.OperationId ?? LegacyOperationIds.For(proposal.Kind);
        if (operationExecutors is null || !operationExecutors.Any(executor =>
                string.Equals(executor.OperationId, operationId, StringComparison.Ordinal)))
        {
            return Results.Problem(
                title: "Operation executor unavailable",
                detail: $"No operation executor is registered for proposal type '{proposal.Kind}' " +
                    $"(operation '{operationId}'). " +
                    "Register an executor for this operation before approving the proposal.",
                statusCode: StatusCodes.Status422UnprocessableEntity,
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = "operation-executor-unavailable",
                    ["operationType"] = proposal.Kind.ToString(),
                    ["operationId"] = operationId,
                });
        }

        try
        {
            if (proposal.Evidence is not null && string.IsNullOrWhiteSpace(tenantContext?.TenantId))
            {
                return Results.Problem(
                    detail: "A resolved tenant is required to approve this proposal.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var approvalActor = CanonicalSecurityActor.Resolve(context.User)?.ActorId;
            if (approvalActor is null) throw new HumanApprovalRequiredException();
            var resolved = await gateway.ApplyApprovedProposalAsync(
                id,
                new OperationProposalApprovalContext
                {
                    ApprovedBy = approvalActor,
                    TenantId = tenantContext?.TenantId ?? string.Empty,
                },
                context.RequestAborted)
                .ConfigureAwait(false);
            if (resolved == null)
            {
                return Results.NotFound();
            }

            if (TryGetRestoreRefusalProblem(resolved) is { } refusalProblem)
            {
                return refusalProblem;
            }

            return Results.Json(await NamedDetailAsync(resolved, context).ConfigureAwait(false),
                ProposalJsonContext.Default.ProposalDetailResponse);
        }
        catch (HumanApprovalRequiredException exception)
        {
            return Results.Problem(detail: exception.Message, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (InvalidOperationException ex) when (ex is not ServiceUnavailableException)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static IResult? TryGetRestoreRefusalProblem(OperationProposal resolved)
    {
        if (resolved.Status != OperationProposalStatus.Failed
            || resolved.Kind != OperationClass.Deploy
            || PreMigrationRestoreCodes.ReadRefusalCode(resolved.ResolutionReason) is not { } code)
        {
            return null;
        }

        return Results.Problem(
            title: "Rollback blocked by restore readiness",
            detail: resolved.ResolutionReason,
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?>
            {
                ["code"] = code,
                ["proposalId"] = resolved.ProposalId,
                ["proposalStatus"] = resolved.Status.ToString(),
                ["blockingReasons"] = resolved.Plan.BlockingReasons,
            });
    }

    private static async Task<IResult?> DenyNonHumanApprovalAsync(
        OperationProposal proposal, string actor, HttpContext context)
    {
        try
        {
            OperationHumanApprovalAuthority.RefuseNonHumanTransport(context);
        }
        catch (HumanApprovalRequiredException exception)
        {
            await OperationApprovalDenialRecorder.RecordAsync(
                context.RequestServices.GetRequiredService<IServiceScopeFactory>(),
                new() { Subject = OperationApprovalDenialSubject.For(proposal), Actor = actor, Reason = OperationApprovalDenialReason.HumanSessionRequired, Decision = OperationApprovalDecision.Approve },
                context.RequestAborted).ConfigureAwait(false);
            return Results.Problem(detail: exception.Message, statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }

    internal const string HumanRejectionRequiredMessage =
        "Rejecting a proposal requires a live interactive browser session. Open the proposal in Console; MCP tokens and API keys cannot reject it.";

    private static async Task<IResult?> DenyNonHumanRejectionAsync(
        OperationProposal proposal, string actor, HttpContext context)
    {
        try
        {
            await context.RequestServices.GetRequiredService<OperationHumanApprovalAuthority>()
                .VerifyRejectionAsync(proposal, context).ConfigureAwait(false);
            return null;
        }
        catch (HumanApprovalRequiredException)
        {
            await OperationApprovalDenialRecorder.RecordAsync(
                context.RequestServices.GetRequiredService<IServiceScopeFactory>(),
                new() { Subject = OperationApprovalDenialSubject.For(proposal), Actor = actor, Reason = OperationApprovalDenialReason.HumanSessionRequired, Decision = OperationApprovalDecision.Reject },
                context.RequestAborted).ConfigureAwait(false);
            return Results.Problem(detail: HumanRejectionRequiredMessage, statusCode: StatusCodes.Status403Forbidden);
        }
    }

    private static async Task<IResult> HandleOpenApprovalReview(
        string id, HttpContext context,
        [FromServices] OperationHumanApprovalAuthority authority,
        [FromServices] IOperationProposalStore? proposalStore = null,
        [FromServices] ITenantContext? tenantContext = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!UnavailableOperationProposalStore.IsDurable(proposalStore)) return ControlPlaneUnavailable(context);
        try
        {
            OperationHumanApprovalAuthority.RefuseNonHumanTransport(context);
            var proposal = await proposalStore.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
            if (proposal is null
                || !OperationTenantAuthorization.CanAccess(context, proposal.TenantId)
                || (proposal.Evidence is not null
                    && !string.Equals(proposal.Evidence.TenantId, tenantContext?.TenantId, StringComparison.Ordinal)))
            {
                return Results.NotFound();
            }

            proposal = await SettleAsync(proposal, context).ConfigureAwait(false);
            var review = await authority.OpenReviewAsync(proposal, context).ConfigureAwait(false);
            var staleReason = await ReadStaleReasonAsync(proposal, context).ConfigureAwait(false);
            var detail = await ProposalActorNames.For(context).NameAsync(ToDetail(proposal, staleReason: staleReason), proposal)
                .ConfigureAwait(false);
            return Results.Json(new ProposalHumanReviewResponse { Proposal = detail, Review = review },
                ProposalHumanReviewJsonContext.Default.ProposalHumanReviewResponse);
        }
        catch (HumanApprovalRequiredException exception)
        {
            return Results.Problem(detail: exception.Message, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (InvalidOperationException exception) when (exception is not ServiceUnavailableException)
        {
            return Results.Problem(detail: exception.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> HandleRejectProposal(
        string id,
        [FromBody] RejectProposalRequest? request,
        [FromServices] IPermissionResolver permissionResolver,
        HttpContext context,
        [FromServices] IOperationGateway? gateway = null,
        [FromServices] IOperationProposalStore? proposalStore = null,
        [FromServices] ITenantContext? tenantContext = null)
    {
        if (gateway is null || !UnavailableOperationProposalStore.IsDurable(proposalStore))
        {
            return ControlPlaneUnavailable(context);
        }

        if (string.IsNullOrWhiteSpace(request?.Reason))
        {
            return Results.Problem(detail: "A rejection reason is required.", statusCode: StatusCodes.Status400BadRequest);
        }

        var actor = ConsolePrincipal.ResolveActorId(context.User);
        var denied = await EnsureApprovePermissionAsync(permissionResolver, actor, context).ConfigureAwait(false);
        if (denied != null)
        {
            return denied;
        }

        var proposal = await proposalStore.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (proposal is null || !OperationTenantAuthorization.CanAccess(context, proposal.TenantId)
            || (proposal.Evidence is not null
                && !string.Equals(proposal.Evidence.TenantId, tenantContext?.TenantId, StringComparison.Ordinal)))
        {
            return Results.NotFound();
        }

        var scopeDenied = EnsureProposalScope(context, proposal);
        if (scopeDenied != null)
        {
            return scopeDenied;
        }

        // Only a person in an interactive Console session may reject a proposal.
        var humanDenial = await DenyNonHumanRejectionAsync(proposal, actor!, context).ConfigureAwait(false);
        if (humanDenial is not null) return humanDenial;

        try
        {
            var resolved = await gateway.RejectProposalAsync(id, actor!, request.Reason, context.RequestAborted)
                .ConfigureAwait(false);
            return resolved == null
                ? Results.NotFound()
                : Results.Json(await NamedDetailAsync(resolved, context).ConfigureAwait(false),
                    ProposalJsonContext.Default.ProposalDetailResponse);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult?> EnsureApproverAsync(
        IPermissionResolver permissionResolver,
        IOperationProposalStore proposalStore,
        string proposalId,
        string? actor,
        HttpContext context)
    {
        var denied = await EnsureApprovePermissionAsync(permissionResolver, actor, context).ConfigureAwait(false);
        if (denied != null)
        {
            return denied;
        }

        var proposal = await proposalStore.GetAsync(proposalId, context.RequestAborted).ConfigureAwait(false);
        var tenantContext = context.RequestServices.GetService<ITenantContext>();
        if (proposal is null
            || !OperationTenantAuthorization.CanAccess(context, proposal.TenantId)
            || (proposal.Evidence is not null
                && !string.Equals(proposal.Evidence.TenantId, tenantContext?.TenantId, StringComparison.Ordinal)))
        {
            return Results.NotFound();
        }

        var scopeDenied = EnsureProposalScope(context, proposal);
        if (scopeDenied != null)
        {
            return scopeDenied;
        }

        return null;
    }

    private static IResult? EnsureProposalScope(HttpContext context, OperationProposal proposal) =>
        OperationApprovalAuthorization.PermitsOperationScope(context.User, proposal)
            ? null
            : Results.Problem(
                detail: "The bearer scope does not authorize a decision on this operation proposal.",
                statusCode: StatusCodes.Status403Forbidden);

    private static async Task<IResult?> EnsureApprovePermissionAsync(
        IPermissionResolver permissionResolver,
        string? actor,
        HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            return Results.Problem(detail: "Unauthenticated.", statusCode: StatusCodes.Status401Unauthorized);
        }

        var authorization = new OperationApprovalAuthorization(
            permissionResolver,
            context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>());
        return await authorization.CanDecideAsync(context.User, context.RequestAborted).ConfigureAwait(false)
            ? null
            : Results.Problem(
                detail: "Approving an operation proposal requires the 'approve' permission.",
                statusCode: StatusCodes.Status403Forbidden);
    }

    private static Task<ProposalDetailResponse> NamedDetailAsync(OperationProposal proposal, HttpContext context)
        => ProposalActorNames.For(context).NameAsync(ToDetail(proposal), proposal);

    // The filtered list indexes approval records; detail reads include the bound execution outcome.
    private static ProposalSummaryResponse ToSummary(OperationProposal proposal) => new()
    {
        ProposalId = proposal.ProposalId,
        Kind = proposal.Kind.ToString(),
        Status = proposal.Status.ToString(),
        RequestedBy = proposal.RequestedBy,
        RequestedByAgent = proposal.RequestedByAgent,
        FindingId = proposal.AutonomyMetadata?.FindingId,
        AutonomyRule = proposal.AutonomyMetadata?.Rule,
        ActionDiscriminator = proposal.AutonomyMetadata?.ActionDiscriminator,
        Summary = proposal.Plan.Summary,
        RiskLevel = proposal.Plan.RiskLevel.ToString(),
        CreatedAt = proposal.CreatedAt,
        UpdatedAt = proposal.UpdatedAt,
    };

    // One proposal whose target cannot be read must not take the whole approval queue down with it.
    private static async Task<OperationProposal> SettleListedAsync(OperationProposal proposal, HttpContext context)
    {
        try
        {
            return await SettleAsync(proposal, context).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSettlementFailed(
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ProposalEndpoints)),
                proposal.ProposalId,
                ex);
            return proposal;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check whether proposal {ProposalId} is still approvable")]
    private static partial void LogSettlementFailed(ILogger logger, string proposalId, Exception exception);

    private static Task<OperationProposal> SettleAsync(OperationProposal proposal, HttpContext context)
        => context.RequestServices.GetService<IOperationProposalSettlement>() is { } settlement
            ? settlement.SettleAsync(proposal, context.RequestAborted)
            : Task.FromResult(proposal);

    private static bool RequiresFreshProposal(OperationProposal proposal) =>
        proposal.Status is OperationProposalStatus.Planned or OperationProposalStatus.AwaitingApproval
        && proposal.Initiation is not { Version: OperationInitiationEvidence.CurrentVersion };

    private static async Task<string?> ReadStaleReasonAsync(OperationProposal proposal, HttpContext context)
    {
        if (await ServicePublishProposalFreshness.ReadPinStateAsync(proposal, context.RequestServices, context.RequestAborted)
                .ConfigureAwait(false) == ServicePublishPinState.Stale)
        {
            return LayerPublicationBaseChanged.ProposalReason;
        }

        return await StylePresetProposalFreshness.ReadPinStateAsync(proposal, context.RequestServices, context.RequestAborted)
                .ConfigureAwait(false) == StylePresetPinState.Stale
            ? StylePresetProposalTargetChanged.ProposalReason
            : null;
    }

    private static ProposalDetailResponse ToDetail(
        OperationProposal proposal, OperationProposalExecutionView? execution = null,
        string? staleReason = null) => new()
        {
            ProposalId = proposal.ProposalId,
            OperationId = proposal.OperationId,
            Version = proposal.Version,
            PlanHash = proposal.SealedPlanHash,
            Initiation = proposal.Initiation?.Kind.ToString() ?? "Unknown",
            ApprovalChannel = proposal.HumanApproval?.Channel,
            RequiresReproposal = StaleTargetReason(proposal, execution, staleReason) is not null || RequiresFreshProposal(proposal),
            ApprovalRemediation = ApprovalRemediationFor(proposal, execution, staleReason),
            Kind = proposal.Kind.ToString(),
            Status = execution?.Status ?? proposal.Status.ToString(),
            RequestedBy = proposal.RequestedBy,
            RequestedByAgent = proposal.RequestedByAgent,
            FindingId = proposal.AutonomyMetadata?.FindingId,
            AutonomyRule = proposal.AutonomyMetadata?.Rule,
            ActionDiscriminator = proposal.ActionDiscriminator ?? proposal.AutonomyMetadata?.ActionDiscriminator,
            Summary = proposal.Plan.Summary,
            Diff = proposal.Plan.Diff,
            DryRun = proposal.Plan.DryRun,
            ExecutionPayload = SanitizeExecutionPayload(proposal.Plan.ExecutionPayload),
            RiskLevel = proposal.Plan.RiskLevel.ToString(),
            BlockingReasons = proposal.Plan.BlockingReasons,
            Warnings = proposal.Plan.Warnings,
            GuardrailTier = proposal.GuardrailDecision?.Tier.ToString(),
            ResolvedBy = proposal.ResolvedBy,
            ResolutionReason = execution?.ResolutionReason ?? proposal.ResolutionReason,
            ExecutionOperationId = proposal.ExecutionOperationId,
            CreatedAt = proposal.CreatedAt,
            UpdatedAt = execution?.UpdatedAt ?? proposal.UpdatedAt,
            ResolvedAt = proposal.ResolvedAt,
        };

    // A publish or style preset whose pinned target changed can only succeed as a fresh proposal.
    private static string? StaleTargetReason(
        OperationProposal proposal, OperationProposalExecutionView? execution, string? liveStaleReason)
    {
        if (liveStaleReason is not null)
        {
            return liveStaleReason;
        }

        var status = execution?.Status ?? proposal.Status.ToString();
        var reason = execution?.ResolutionReason ?? proposal.ResolutionReason;
        if (ServicePublishProposalFreshness.FailedOnStalePin(proposal, status, reason))
        {
            return LayerPublicationBaseChanged.ProposalReason;
        }

        return StylePresetProposalFreshness.FailedOnStalePin(proposal, status, reason)
            ? StylePresetProposalTargetChanged.ProposalReason
            : null;
    }

    private static string? ApprovalRemediationFor(
        OperationProposal proposal, OperationProposalExecutionView? execution, string? staleReason)
    {
        if (StaleTargetReason(proposal, execution, staleReason) is { } reason)
        {
            return reason;
        }

        return RequiresFreshProposal(proposal)
            ? "Create a fresh proposal with a new idempotency key, then reopen it in Console for human approval."
            : null;
    }

    internal static string? SanitizeExecutionPayload(string? executionPayload)
    {
        if (string.IsNullOrWhiteSpace(executionPayload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(executionPayload);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                WriteSanitizedElement(writer, document.RootElement);
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            // A payload that cannot be parsed cannot be redacted, so it is withheld.
            return null;
        }
    }

    private enum ScalarRedaction
    {
        Preserve,
        Redact,
    }

    private static void WriteSanitizedElement(Utf8JsonWriter writer, JsonElement element)
        => WriteSanitizedElement(writer, element, ScalarRedaction.Preserve);

    private static void WriteSanitizedElement(Utf8JsonWriter writer, JsonElement element, ScalarRedaction redaction)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteSanitizedObject(writer, element);
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteSanitizedElement(writer, item, redaction);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String when redaction == ScalarRedaction.Redact
                || ConfigurationSecretRedactor.LooksCredentialBearing(element.GetString()):
            case JsonValueKind.Number when redaction == ScalarRedaction.Redact:
                writer.WriteStringValue("[REDACTED]");
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteSanitizedObject(Utf8JsonWriter writer, JsonElement element)
    {
        writer.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            writer.WritePropertyName(property.Name);
            var next = IsSensitiveProposalProperty(property.Name)
                ? ScalarRedaction.Redact
                : ScalarRedaction.Preserve;
            WriteSanitizedElement(writer, property.Value, next);
        }

        writer.WriteEndObject();
    }

    private static bool IsSensitiveProposalProperty(string name)
        => AdminConfigOperationExecutor.IsSensitiveParameterName(name)
            || name.Contains("connectionstring", StringComparison.OrdinalIgnoreCase)
            || name.Contains("connection_string", StringComparison.OrdinalIgnoreCase)
            || name.Contains("dsn", StringComparison.OrdinalIgnoreCase)
            || name.Contains("sas", StringComparison.OrdinalIgnoreCase)
            || name.Contains("sharedaccesskey", StringComparison.OrdinalIgnoreCase);
}

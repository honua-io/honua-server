// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using Honua.Core.Features.MultiTenancy.Abstractions;

namespace Honua.Ai.Protocols.Mcp.Resources;

internal sealed class ProposalStatusResource : IMcpResource
{
    public const string Template = McpResourceUris.ProposalsPrefix + "{proposalId}";

    private readonly ILogger<ProposalStatusResource> _logger;

    public ProposalStatusResource(ILogger<ProposalStatusResource> logger)
    {
        _logger = logger;
    }

    public string Family => McpTelemetry.ResourceFamily.Proposals;

    public IReadOnlyList<McpResourceDescriptor> Describe() => [];

    public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() => new[]
    {
        new McpResourceTemplateDescriptor
        {
            UriTemplate = Template,
            Name = "Operation proposal status",
            Description = "Agent-proposed operation lifecycle record including status, risk, plan summary, diff, and dry-run output.",
            MimeType = McpResourceHelpers.JsonMimeType
        }
    };

    public bool CanHandle(string uri)
    {
        if (!uri.StartsWith(McpResourceUris.ProposalsPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = uri.AsSpan(McpResourceUris.ProposalsPrefix.Length);
        return remainder.Length > 0 && !remainder.Contains('/');
    }

    public async Task<McpResourcesReadResult> ReadAsync(
        HttpContext httpContext,
        string uri,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetProposal");
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);

        var proposalId = uri[McpResourceUris.ProposalsPrefix.Length..];
        McpLog.ResourceRead(_logger, Family, uri);

        var store = httpContext.RequestServices.GetService<IOperationProposalStore>();
        if (!Honua.Core.Features.ControlPlane.UnavailableOperationProposalStore.IsDurable(store))
        {
            throw new InvalidOperationException("The operation proposal store is unavailable (durable storage is not configured).");
        }

        var proposal = await store.GetAsync(proposalId, cancellationToken).ConfigureAwait(false)
            ?? throw new GeoprocessingNotFoundException($"Proposal '{proposalId}' was not found.");

        var tenant = httpContext.RequestServices.GetService<ITenantContext>()?.TenantId;
        if (!OperationTenantAuthorization.CanAccess(httpContext, proposal.TenantId)
            || (proposal.Evidence is not null
                && !string.Equals(proposal.Evidence.TenantId, tenant, StringComparison.Ordinal)))
        {
            throw new GeoprocessingNotFoundException($"Proposal '{proposalId}' was not found.");
        }

        var isProposer = McpProposalOwnership.IsProposer(httpContext, principal, proposal);
        if (proposal.OperationId == "studio.content.create-publication-request" && !isProposer)
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "The caller is not authorized to read this Studio publication proposal.",
                resourceType: OperatorResourceType.StudioDraft,
                operation: OperatorOperation.Read);
        }

        if (!isProposer)
        {
            await EnsureNonProposerAuthorizedAsync(httpContext, proposal, cancellationToken).ConfigureAwait(false);
        }

        if (httpContext.RequestServices.GetService<IOperationProposalSettlement>() is { } settlement)
        {
            proposal = await settlement.SettleAsync(proposal, cancellationToken).ConfigureAwait(false);
        }

        var operation = proposal.Audit.OperationInstanceId is { Length: > 0 } operationInstanceId
            ? await (httpContext.RequestServices.GetService<IOperationInstanceStore>()
                ?? throw new InvalidOperationException("The canonical operation instance store is unavailable."))
                .GetAsync(operationInstanceId, cancellationToken).ConfigureAwait(false)
            : null;
        var isStudioPublication = proposal.OperationId == "studio.content.create-publication-request";
        var isActive = isStudioPublication && proposal.Status == OperationProposalStatus.Succeeded;
        var execution = OperationProposalExecutionView.From(proposal, operation);
        var resource = new McpProposalResource
        {
            ProposalId = proposal.ProposalId,
            OperationInstanceId = proposal.Audit.OperationInstanceId,
            AuditId = proposal.Audit.AuditId,
            CorrelationId = proposal.Audit.CorrelationId,
            Kind = proposal.Kind.ToString(),
            Status = isActive ? "Active" : execution.Status,
            Summary = proposal.Plan.Summary,
            RiskLevel = proposal.Plan.RiskLevel.ToString(),
            Diff = proposal.Plan.Diff,
            DryRun = proposal.Plan.DryRun,
            BlockingReasons = proposal.Plan.BlockingReasons,
            Warnings = proposal.Plan.Warnings,
            ResolvedBy = proposal.ResolvedBy,
            ResolutionReason = execution.ResolutionReason,
            RequiresReproposal = RequiresReproposal(execution),
            ExecutionOperationId = proposal.ExecutionOperationId,
            ResourceIds = isProposer && ReportsResourceIds(proposal, operation) ? operation!.ResourceIds : null,
            PublicationId = isActive && operation?.ResourceIds.TryGetValue("publicationId", out var publicationId) == true
                ? publicationId
                : null,
            ActiveUrl = isActive && operation?.ResourceIds.TryGetValue("activeUrl", out var activeUrl) == true
                ? activeUrl
                : null,
            CreatedAt = proposal.CreatedAt,
            UpdatedAt = execution.UpdatedAt,
        };

        return McpResourceHelpers.SingleJsonContent(uri, resource, McpJsonContext.Default.McpProposalResource);
    }

    // A publish whose target changed after it was proposed can only succeed as a fresh proposal.
    private static bool RequiresReproposal(OperationProposalExecutionView execution)
        => execution.Status is nameof(OperationProposalStatus.Rejected) or nameof(OperationProposalStatus.Failed)
            && string.Equals(
                execution.ResolutionReason,
                LayerPublicationBaseChanged.ProposalReason,
                StringComparison.Ordinal);

    // The proposer reads back what its approved call created: a Studio item, a published service
    // layer, or the result of an approved agent tool call (the ingested table or the cancelled job).
    private static bool ReportsResourceIds(OperationProposal proposal, OperationHandle? operation)
        => proposal.Status == OperationProposalStatus.Succeeded
            && proposal.OperationId is "studio.draft.create" or "studio.draft.save-version" or "studio.content.reopen-version"
                or McpApprovedToolCall.OperationId or PublishServiceTool.PublishOperationId
            && operation?.Status == OperationHandleStatus.Completed
            && operation.OperationId == proposal.OperationId
            && string.Equals(operation.TenantId, proposal.TenantId, StringComparison.Ordinal);

    private static async Task EnsureNonProposerAuthorizedAsync(
        HttpContext httpContext,
        OperationProposal proposal,
        CancellationToken cancellationToken)
    {
        var resourceType = proposal.Kind is OperationClass.Deploy or OperationClass.MetadataRelease
            ? OperatorResourceType.Deployment
            : OperatorResourceType.Catalog;
        var adminAuthorized = await OperationAdminAuthorization
            .IsAuthorizedAsync(httpContext, httpContext.User, OperationSideEffectClass.ReadOnly, cancellationToken)
            .ConfigureAwait(false);
        if (!adminAuthorized)
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller is not authorized to read another user's operation proposal.",
                resourceType: resourceType,
                operation: OperatorOperation.Read);
        }

        var authorization = httpContext.RequestServices.GetService<IGeoprocessingJobService>()
            ?? throw new InvalidOperationException("The authorization service is unavailable.");
        await authorization.EnsureCallerAuthorizedAsync(
            httpContext.User,
            resourceType,
            OperatorOperation.Read,
            cancellationToken).ConfigureAwait(false);
    }
}

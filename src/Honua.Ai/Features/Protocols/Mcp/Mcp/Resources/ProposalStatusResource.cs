// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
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
    // Leave room for the rest of the proposal status envelope to stay under 16 KB.
    private const int MaxInlineExecutionPayloadBytes = 8 * 1024;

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

        var isProposer = ProposalContentAccess.IsProposer(principal, proposal);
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
        var execution = OperationProposalExecutionView.From(proposal, operation);
        var reviewView = httpContext.RequestServices.GetService<IProposalReviewView>()
            ?? throw new InvalidOperationException("The proposal review view service is unavailable.");
        var reviewed = reviewView.ForProposal(ProposalContentAccess.ForCaller(httpContext, proposal));
        var executionPayload = isProposer ? BoundedExecutionPayload(reviewed.ExecutionPayload) : null;
        var resource = new McpProposalResource
        {
            ProposalId = proposal.ProposalId,
            OperationInstanceId = proposal.Audit.OperationInstanceId,
            AuditId = proposal.Audit.AuditId,
            CorrelationId = proposal.Audit.CorrelationId,
            Kind = proposal.Kind.ToString(),
            Status = execution.Status,
            Summary = reviewed.Summary,
            RiskLevel = proposal.Plan.RiskLevel.ToString(),
            Diff = executionPayload is null ? reviewed.DiffWithoutExecutionPayload ?? reviewed.Diff : reviewed.Diff,
            ExecutionPayload = executionPayload,
            DryRun = reviewed.DryRun,
            BlockingReasons = reviewed.BlockingReasons,
            Warnings = reviewed.Warnings,
            ResolvedBy = proposal.ResolvedBy,
            ResolutionReason = ProposalContentAccess.ForCaller(httpContext, proposal, execution).ResolutionReason,
            RequiresReproposal = RequiresReproposal(execution),
            ExecutionOperationId = proposal.ExecutionOperationId,
            ResourceIds = isProposer && ReportsResourceIds(proposal, operation) ? operation!.ResourceIds : null,
            CreatedAt = proposal.CreatedAt,
            UpdatedAt = execution.UpdatedAt,
        };

        return McpResourceHelpers.SingleJsonContent(uri, resource, McpJsonContext.Default.McpProposalResource);
    }

    private static string? BoundedExecutionPayload(string? payload)
        => payload is not null && Encoding.UTF8.GetByteCount(payload) <= MaxInlineExecutionPayloadBytes
            ? payload
            : null;

    // A publish or style preset whose pinned target changed after it was proposed can only succeed as a fresh proposal.
    private static bool RequiresReproposal(OperationProposalExecutionView execution)
        => execution.Status is nameof(OperationProposalStatus.Rejected) or nameof(OperationProposalStatus.Failed)
            && (string.Equals(execution.ResolutionReason, LayerPublicationBaseChanged.ProposalReason, StringComparison.Ordinal)
                || string.Equals(execution.ResolutionReason, StylePresetProposalTargetChanged.ProposalReason, StringComparison.Ordinal));

    private static bool ReportsResourceIds(OperationProposal proposal, OperationHandle? operation)
        => proposal.Status == OperationProposalStatus.Succeeded
            && proposal.OperationId is McpApprovedToolCall.OperationId or PublishServiceTool.PublishOperationId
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
            // Return 404 rather than 403 so non-proposers cannot probe whether a proposal ID exists.
            throw new GeoprocessingNotFoundException($"Proposal '{proposal.ProposalId}' was not found.");
        }

        var authorization = httpContext.RequestServices.GetService<IGeoprocessingJobService>()
            ?? throw new InvalidOperationException("The authorization service is unavailable.");
        try
        {
            await authorization.EnsureCallerAuthorizedAsync(
                httpContext.User,
                resourceType,
                OperatorOperation.Read,
                cancellationToken).ConfigureAwait(false);
        }
        catch (GeoprocessingAuthorizationException ex) when (!ex.RequiresAuthentication)
        {
            throw new GeoprocessingNotFoundException($"Proposal '{proposal.ProposalId}' was not found.");
        }
    }
}

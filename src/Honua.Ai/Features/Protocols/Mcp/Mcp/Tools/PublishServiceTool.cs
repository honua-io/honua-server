// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Infrastructure.Authentication;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Mrtr;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class PublishServiceTool : IMcpTool, IMcpInputRequiredTool
{
    public const string ToolName = "honua_publish_service";

    // The operation id is a literal because this assembly cannot reference the server assembly.
    public const string PublishOperationId = "service.publish";

    private readonly ILogger<PublishServiceTool> _logger;

    public PublishServiceTool(ILogger<PublishServiceTool> logger)
    {
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ProposesChange;

    public bool Resumes(McpRequestStateKind kind) => kind == McpRequestStateKind.Approval;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Publish service",
        Description = "Publish a table as a layer via service.publish. An agent's call files a proposal; nothing is published until one person approves it. Read honua://proposals/{proposalId} "
            + "until Succeeded. If it reports requiresReproposal, the target service or folder changed: call this tool again.",
        InputSchema = McpToolSchemas.PublishServiceArgumentSchema,
        OutputSchema = McpToolOutputSchemas.PublishServiceOutputSchema,
        // Write tool: it mutates the catalog by creating a new published layer.
        // Not destructive (it creates rather than destroys state). Not idempotent:
        // service.publish does not honor an idempotency key, so a replay publishes
        // a second layer.
        Annotations = McpToolAnnotationSets.Write("Publish service", destructive: false, idempotent: false)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("PublishService");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpPublishServiceArgument);
        var authorizationOutcome = await ServicePublishMcpAuthorization
            .EnsureAuthorizedAndApprovedAsync(httpContext, principal, cancellationToken)
            .ConfigureAwait(false);

        var requester = new ApprovalRequester(PublishOperationId, McpAuthorizationHelper.ResolveActorId(principal))
        {
            OnCompleted = (operation, _) => Task.FromResult(PublishResponse(operation)),
            OnRunning = PublishResponse,
        };
        if (await ApprovalContinuation.TryResumeAsync(httpContext, requester, cancellationToken).ConfigureAwait(false) is { } resumed)
        {
            return resumed;
        }

        var invoker = httpContext.RequestServices.GetService<IOperationInvoker>();
        if (invoker is null)
        {
            return McpToolHelpers.ErrorResult(
                new InvalidOperationException("The operations toolset is unavailable (no IOperationInvoker is registered in this composition)."));
        }

        var request = BuildRequest(argument);
        var context = PolicyContext(httpContext, authorizationOutcome);

        var handle = await invoker.SubmitAsync(request, context, cancellationToken).ConfigureAwait(false);

        return ApprovalContinuation.TryRequest(httpContext, handle) ?? PublishResponse(handle);
    }

    internal static OperationPolicyContext PolicyContext(HttpContext httpContext, string authorizationOutcome)
    {
        var principal = httpContext.User;
        return new OperationPolicyContext
        {
            PrincipalId = McpAuthorizationHelper.ResolveActorId(principal),
            TenantId = httpContext.RequestServices.GetService<ITenantContext>()?.TenantId,
            SchemaName = httpContext.RequestServices.GetService<ISchemaContext>()?.CurrentSchema,
            AuthorizationOutcome = authorizationOutcome,
            Roles = AgentPrincipal.EffectiveRoles(httpContext),
            ScopeGoverned = Honua.Core.Features.Authorization.Domain.OperatorScopeCatalog.IsScopeGoverned(principal),
            RecognizedScopes = Honua.Core.Features.Authorization.Domain.OperatorScopeCatalog
                .CollectRecognizedScopes(principal).OrderBy(scope => scope, StringComparer.Ordinal).ToArray(),
        };
    }

    private static OperationRequest BuildRequest(McpPublishServiceArgument argument)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["schema"] = argument.Schema,
            ["table"] = argument.Table,
            ["layerName"] = argument.LayerName,
            ["description"] = argument.Description,
            ["geometryColumn"] = argument.GeometryColumn,
            ["geometryType"] = argument.GeometryType,
            ["primaryKey"] = argument.PrimaryKey,
        };

        if (argument.Srid is { } srid)
        {
            parameters["srid"] = srid.ToString(CultureInfo.InvariantCulture);
        }

        if (argument.FolderId.IsSpecified)
        {
            parameters["folderId"] = argument.FolderId.Value;
        }

        if (argument.PublicName is not null)
        {
            parameters["publicName"] = argument.PublicName;
        }

        if (argument.Namespace is not null)
        {
            parameters["namespace"] = argument.Namespace;
        }

        if (argument.ExactTypes == true)
        {
            parameters["exactTypes"] = "true";
        }

        return new OperationRequest
        {
            OperationId = PublishOperationId,
            ConnectionId = argument.ConnectionId,
            ServiceName = argument.ServiceName,
            Fields = argument.Fields ?? [],
            Parameters = parameters,
        };
    }

    private static McpToolsCallResult PublishResponse(OperationHandle handle)
    {
        var result = McpToolHelpers.SuccessResult(Project(handle), McpJsonContext.Default.McpPublishServiceOutput);
        result.IsError = handle.Status is OperationHandleStatus.Failed or OperationHandleStatus.Denied;
        return result;
    }

    private static McpPublishServiceOutput Project(OperationHandle handle)
    {
        var output = new McpPublishServiceOutput
        {
            Status = handle.Status.ToString(),
            RequiresApproval = handle.Status == OperationHandleStatus.RequiresApproval,
            OperationId = handle.OperationId,
            OperationInstanceId = handle.OperationInstanceId,
            HandleId = handle.HandleId,
            Durable = handle.EvidenceRefs.Contains(
                Honua.Core.Features.Operations.Services.NonDurableDirectOperationInstanceStore.NonDurableEvidenceRef,
                StringComparer.Ordinal)
                ? false
                : null,
            ProposalId = handle.ProposalId,
            ProposalUri = AwaitsProposal(handle) ? McpResourceUris.ProposalUri(handle.ProposalId!) : null,
            NextStep = AwaitsProposal(handle) ? ProposalNextStep(handle.ProposalId!) : null,
            CorrelationId = handle.CorrelationId,
            AuditId = handle.AuditId,
            CreatedAt = handle.CreatedAt,
            UpdatedAt = handle.UpdatedAt,
            AuthorizationOutcome = handle.AuthorizationOutcome,
            PolicyOutcome = handle.PolicyDecision?.ToString(),
            JobId = handle.JobId,
            ApprovalLane = handle.ApprovalLane,
            MetadataRevision = handle.MetadataRevision,
            Summary = handle.Result?.Summary,
            Message = handle.Reason,
            Details = handle.Result?.Details ?? new Dictionary<string, string>(StringComparer.Ordinal),
            ResourceIds = handle.ResourceIds,
            EvidenceRefs = handle.EvidenceRefs,
        };

        if (handle.Result is { } result)
        {
            if (result.Details.TryGetValue("storageLayerId", out var storageLayerId))
            {
                output.StorageLayerId = storageLayerId;
            }
            if (result.Details.TryGetValue("serviceLayerIndex", out var serviceLayerIndex))
            {
                output.ServiceLayerIndex = serviceLayerIndex;
            }

            if (result.Details.TryGetValue("serviceName", out var serviceName))
            {
                output.ServiceName = serviceName;
                output.ServiceUri = McpResourceUris.PublishedServiceUri(serviceName);
            }
        }

        return output;
    }

    private static bool AwaitsProposal(OperationHandle handle)
        => handle.Status == OperationHandleStatus.RequiresApproval && !string.IsNullOrWhiteSpace(handle.ProposalId);

    private static string ProposalNextStep(string proposalId)
        => $"Read {McpResourceUris.ProposalUri(proposalId)} until status is Succeeded; its resourceIds carry "
            + "serviceName, serviceLayerIndex and storageLayerId for the published layer. "
            + McpApprovalProposals.Unresolved;
}

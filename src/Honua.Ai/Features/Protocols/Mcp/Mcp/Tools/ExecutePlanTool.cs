// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Licensing;
using Honua.Ai.Protocols.Mcp.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class ExecutePlanTool : IMcpProposingTool
{
    public const string ToolName = "honua_execute_plan";

    internal const string AgentApprovalPolicyRef = GeoprocessingJobService.AgentPlanExecutionPolicyRef;

    internal const string AgentApprovalGuidance =
        "Agent plan execution requires one human approval in every edition; the call files that proposal.";

    private const string ProtocolMetadataSource = "honua.mcp";

    private static readonly IReadOnlyDictionary<string, string> SubmissionMetadata =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["submittedVia"] = ProtocolMetadataSource };

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<ExecutePlanTool> _logger;

    public ExecutePlanTool(IGeoprocessingJobService jobService, ILogger<ExecutePlanTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Execution;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

    public McpToolApprovalPolicy? ApprovalPolicy => new(AgentApprovalPolicyRef, AgentApprovalGuidance);

    public async Task AuthorizeAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Process, OperatorOperation.Execute, cancellationToken)
            .ConfigureAwait(false);
    }

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Execute plan",
        Description = "Propose running a plan. The call validates the plan and returns a proposalId (status AwaitingApproval); "
            + "nothing runs until one person approves it in Console Approvals. Read honua://proposals/{proposalId} until "
            + "status is Succeeded: its executionOperationId is the jobId. Rejected, Expired or Failed means it did not run. "
            + "Then poll honua_list_jobs, or read honua://jobs/{jobId} with resources/read, until it is terminal "
            + "(Succeeded, Failed or Cancelled); read honua_get_job_results or honua://jobs/{jobId}/results, and "
            + "publish a FeatureLayer result with honua_publish_result.",
        InputSchema = McpToolSchemas.ExecutePlanArgumentSchema,
        OutputSchema = McpToolOutputSchemas.ExecuteOutputSchema,
        // Write tool: it submits server-side work. Idempotent because it honors
        // the optional idempotencyKey (replays return the same job record);
        // non-destructive because it creates a new job rather than destroying state.
        Annotations = McpToolAnnotationSets.Write("Execute plan", destructive: false, idempotent: true)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ExecutePlan");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var (principal, plan, idempotencyKey) = await PrepareAsync(httpContext, arguments, cancellationToken)
            .ConfigureAwait(false);
        var jobRecord = await _jobService
            .SubmitJobAsync(plan, idempotencyKey, principal, SubmissionMetadata, cancellationToken)
            .ConfigureAwait(false);

        // When the call is part of a streamable-HTTP session
        // and the server-initiated stream is on, stream the job's progress to the
        // session's GET /mcp SSE channel. The stream is off by default, and a
        // job-store poll then has no channel that can deliver the frames.
        // Resolved leniently so a lightweight test host
        // (no session services registered) keeps working.
        StartProgressStreaming(httpContext, jobRecord.OperationId, principal);

        var output = new McpExecuteOutput
        {
            JobId = jobRecord.OperationId,
            Status = jobRecord.Status.ToString(),
            CreatedAt = jobRecord.CreatedAt,
            ResourceUri = McpResourceUris.JobUri(jobRecord.OperationId)
        };

        return McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpExecuteOutput);
    }

    public async Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ProposePlan");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var (principal, plan, idempotencyKey) = await PrepareAsync(httpContext, arguments, cancellationToken)
            .ConfigureAwait(false);
        var proposal = await _jobService
            .ProposeJobAsync(
                new GeoprocessingJobProposalRequest
                {
                    Plan = plan,
                    IdempotencyKey = idempotencyKey,
                    ProtocolMetadata = SubmissionMetadata,
                },
                principal,
                cancellationToken)
            .ConfigureAwait(false);

        return McpApprovalProposals.Result(new McpProposalReceipt
        {
            ProposalId = proposal.ProposalId,
            PolicyRef = proposal.PolicyRef,
            Summary = DescribePlan(plan),
            NextStep = $"Read {McpResourceUris.ProposalUri(proposal.ProposalId)} until status is Succeeded; its "
                + "executionOperationId is the jobId to poll with honua://jobs/{jobId}. " + McpApprovalProposals.Unresolved,
        });
    }

    private static string DescribePlan(AnalysisPlan plan)
        => $"Run plan '{plan.PlanId}': "
            + string.Join(", ", plan.Steps.Select(step => $"{step.StepId} ({step.ProcessId ?? step.Kind.ToString()})"))
            + ".";

    private async Task<(ClaimsPrincipal Principal, AnalysisPlan Plan, string? IdempotencyKey)> PrepareAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        await McpCentralApprovalGate.EnsureToolAuthorizedAsync(httpContext, this, cancellationToken)
            .ConfigureAwait(false);
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);

        // Pro spec-apply gate: MCP execute is an agentic execution tool
        // that submits server-side work, so it routes through the same
        // ai.spec-apply entitlement as POST /v1/spec/apply. Discovery/query MCP
        // tools stay ungated (Community).
        var entitlement = LicenseGate.CheckEntitlement(
            httpContext.RequestServices,
            FeatureCatalog.AiSpecApplyKey);
        if (!entitlement.IsActive)
        {
            throw new GeoprocessingPreconditionFailedException(entitlement.UpgradeMessage);
        }

        // AI-operations guardrail ladder: agent-initiated execution is a
        // mutating operation, so it also crosses the shared edition-driven policy.
        // Community runs directly; Pro requires the validation-layer entitlement;
        // Enterprise additionally requires the approval-workflows entitlement.
        // This composes with (rather than replaces) the spec-apply gate above,
        // mirroring SpecEndpoints.HandleApplyAsync.
        EnforceGuardrails(httpContext);

        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpExecutePlanArgument);
        var plan = McpToolHelpers.ToDomainPlan(argument.Plan);
        var idempotencyKey = string.IsNullOrWhiteSpace(argument.IdempotencyKey)
            ? null
            : argument.IdempotencyKey;

        return (principal, plan, idempotencyKey);
    }

    private static void StartProgressStreaming(HttpContext httpContext, string jobId, ClaimsPrincipal principal)
    {
        var sessionId = httpContext.Request.Headers[McpSessionManager.SessionHeaderName].ToString();
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        var sessions = httpContext.RequestServices.GetService<McpSessionManager>();
        var bridge = httpContext.RequestServices.GetService<McpJobProgressBridge>();
        if (sessions is null || bridge is null || !sessions.IsValid(sessionId))
        {
            return;
        }

        sessions.AssociateJob(sessionId, jobId);

        // The job-to-session index is recorded above. The background job-store
        // poll only starts when GET /mcp can deliver notifications/message job status.
        var streamEnabled = httpContext.RequestServices.GetService<IOptions<McpOptions>>()
            ?.Value.ServerInitiatedStreamEnabled == true;
        if (streamEnabled)
        {
            bridge.Track(sessionId, jobId, principal);
        }
    }

    private static void EnforceGuardrails(HttpContext httpContext)
    {
        var policy = httpContext.RequestServices.GetService<IAgentGuardrailPolicy>();
        if (policy is null)
        {
            // No policy registered (lightweight test host): preserve Community
            // direct-execution behavior rather than failing closed.
            return;
        }

        var descriptor = new AgentOperationDescriptor
        {
            OperationId = ToolName,
            Protocol = ProtocolMetadataSource,
            IsMutating = true,
            IsDestructive = false,
            SupportsSnapshot = false,
        };

        var decision = policy.Evaluate(descriptor);
        if (!decision.HasGuardrails)
        {
            return;
        }

        // Pro validation layer: the agent-operations entitlement gates execution.
        var operations = LicenseGate.CheckEntitlement(
            httpContext.RequestServices, FeatureCatalog.AiOperationsKey);
        if (!operations.IsActive)
        {
            throw new GeoprocessingPreconditionFailedException(operations.UpgradeMessage);
        }

        // Enterprise approval + policy layer: the approval-workflows entitlement
        // must be provisioned before approval-gated agent execution proceeds.
        if (decision.RequiresApproval)
        {
            var approval = LicenseGate.CheckEntitlement(
                httpContext.RequestServices, FeatureCatalog.AiApprovalWorkflowsKey);
            if (!approval.IsActive)
            {
                throw new GeoprocessingPreconditionFailedException(approval.UpgradeMessage);
            }
        }
    }
}

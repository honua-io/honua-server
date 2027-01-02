// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Licensing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class StartProcessTool : IMcpProposingTool
{
    public const string ToolName = "honua_start_process";

    private static readonly IReadOnlyDictionary<string, string> SubmissionMetadata =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["submittedVia"] = "honua.mcp" };

    private static readonly JsonElement InputSchemaDoc = JsonElement.Parse(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["processId", "inputs"],
          "properties": {
            "processId": {
              "type": "string",
              "minLength": 1,
              "maxLength": 128,
              "description": "Caller-supplied catalog process identifier (for example 'nvidia.geonemo.wildfire_burn_impact')."
            },
            "inputs": {
              "type": "object",
              "description": "Caller-supplied process inputs validated against the active ProcessDefinition and pack admission limits."
            },
            "idempotencyKey": {
              "type": "string",
              "minLength": 1,
              "maxLength": 128,
              "description": "Optional deduplication key so retries reuse an existing GPU job rather than launching duplicate compute."
            },
            "confirmHeavyOperation": {
              "type": "boolean",
              "description": "Explicit human confirmation when dry-run reports requiresHeavyOperationConfirmation=true (agents still require human approval via proposal)."
            }
          }
        }
        """);

    private readonly IGeoprocessingJobService _jobService;
    private readonly IProcessCatalog _processCatalog;
    private readonly ILogger<StartProcessTool> _logger;

    public StartProcessTool(
        IGeoprocessingJobService jobService,
        IProcessCatalog processCatalog,
        ILogger<StartProcessTool> logger)
    {
        _jobService = jobService;
        _processCatalog = processCatalog;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Execution;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

    public McpToolApprovalPolicy? ApprovalPolicy => new(
        ExecutePlanTool.AgentApprovalPolicyRef,
        ExecutePlanTool.AgentApprovalGuidance);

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
        Title = "Start catalog process (async)",
        Description = "Propose running a single cataloged async process (such as a release-pinned GeoNeMo GPU pack) "
            + "with release-governed compute sizing and deterministic tile/GPU-minute estimation. "
            + "Does not accept resourceHints. An agent's call files a proposal and does not submit the job immediately; "
            + "nothing runs until one person approves it. Read honua://proposals/{proposalId} until Succeeded: "
            + "executionOperationId is the jobId. Then poll honua://jobs/{jobId}, read honua://jobs/{jobId}/results, "
            + "and promote verified outputs with honua_publish_result.",
        InputSchema = InputSchemaDoc,
        OutputSchema = McpToolOutputSchemas.StartProcessOutputSchema,
        // Non-idempotent because without the optional idempotencyKey a repeat files a second proposal/job once the first has ended.
        Annotations = McpToolAnnotationSets.Write("Start catalog process", destructive: false, idempotent: false)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("StartProcess");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var (principal, processId, plan, idempotencyKey, dryRun, confirmHeavy) = await PrepareAsync(
            httpContext, arguments, cancellationToken).ConfigureAwait(false);

        var metadata = confirmHeavy
            ? new Dictionary<string, string>(SubmissionMetadata, StringComparer.Ordinal)
            {
                [GeoprocessingJobService.ConfirmHeavyOperationMetadataKey] = "true"
            }
            : SubmissionMetadata;

        var jobRecord = await _jobService
            .SubmitJobAsync(plan, idempotencyKey, principal, metadata, cancellationToken)
            .ConfigureAwait(false);

        var output = new McpStartProcessOutput
        {
            JobId = jobRecord.OperationId,
            ProcessId = processId,
            Status = jobRecord.Status.ToString(),
            CreatedAt = jobRecord.CreatedAt,
            ResourceUri = McpResourceUris.JobUri(jobRecord.OperationId),
            ResultsUri = McpResourceUris.JobResultsUri(jobRecord.OperationId),
            EstimatedTiles = dryRun.EstimatedTiles,
            EstimatedGpuMinutes = dryRun.EstimatedGpuMinutes,
        };

        return McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpStartProcessOutput);
    }

    public async Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ProposeStartProcess");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var (principal, processId, plan, idempotencyKey, dryRun, _) = await PrepareAsync(
            httpContext, arguments, cancellationToken).ConfigureAwait(false);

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

        var estimateNote = dryRun.EstimatedTiles.HasValue
            ? $" (est. {dryRun.EstimatedTiles} tiles, {dryRun.EstimatedGpuMinutes:F2} GPU-minutes)"
            : string.Empty;

        return McpApprovalProposals.Result(new McpProposalReceipt
        {
            ProposalId = proposal.ProposalId,
            PolicyRef = proposal.PolicyRef,
            AlreadyFiled = proposal.AlreadyFiled,
            Summary = $"Start async process '{processId}'{estimateNote}.",
            NextStep = $"Read {McpResourceUris.ProposalUri(proposal.ProposalId)} until status is Succeeded; its "
                + "executionOperationId is the jobId to poll with honua://jobs/{jobId}. " + McpApprovalProposals.Unresolved,
        });
    }

    private async Task<(ClaimsPrincipal Principal, string ProcessId, AnalysisPlan Plan, string? IdempotencyKey, DryRunResult DryRun, bool ConfirmHeavyOperation)> PrepareAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Process, OperatorOperation.Execute, cancellationToken)
            .ConfigureAwait(false);

        var entitlement = LicenseGate.CheckEntitlement(
            httpContext.RequestServices,
            FeatureCatalog.AiSpecApplyKey);
        if (!entitlement.IsActive)
        {
            throw new GeoprocessingPreconditionFailedException(entitlement.UpgradeMessage);
        }

        McpAgentGuardrails.EnforceMutatingTool(httpContext, ToolName);

        if (arguments is { ValueKind: JsonValueKind.Object } rawObj)
        {
            foreach (var prop in rawObj.EnumerateObject())
            {
                if (prop.Name is not ("processId" or "inputs" or "idempotencyKey" or "confirmHeavyOperation"))
                {
                    throw new GeoprocessingValidationException(
                        $"Unsupported argument '{prop.Name}'. Compute sizing cannot be overridden via start_process.");
                }
            }
        }

        var parsed = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpStartProcessArgument);
        var processId = parsed.ProcessId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(processId))
        {
            throw new GeoprocessingValidationException("processId is required.");
        }

        var definition = _processCatalog.GetProcess(processId);
        if (definition is null || definition.ExecutionKind != ProcessExecutionKind.Job)
        {
            throw new GeoprocessingValidationException($"Process '{processId}' is not an executable catalog job process.");
        }

        if (parsed.Inputs is null)
        {
            throw new GeoprocessingValidationException("'inputs' must be a JSON object.");
        }

        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parsed.Inputs)
        {
            inputs[key] = value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : value.GetRawText();
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(parsed.IdempotencyKey) ? null : parsed.IdempotencyKey.Trim();
        var planId = $"start-{definition.ProcessId}-{Digest($"{definition.ProcessId}:{idempotencyKey ?? CanonicalInputs(inputs)}")}";

        var plan = new AnalysisPlan
        {
            PlanId = planId,
            IntentId = $"start-process:{definition.ProcessId}",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step_1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = definition.ProcessId,
                    Inputs = inputs,
                }
            ],
            Outputs = definition.OutputArtifactKinds,
        };

        var dryRun = _jobService.DryRunPlan(plan, principal);
        return (principal, definition.ProcessId, plan, idempotencyKey, dryRun, parsed.ConfirmHeavyOperation == true);
    }

    private static string Digest(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    // Equal inputs get an equal plan id, so a repeated call can be recognized as the same request.
    private static string CanonicalInputs(IReadOnlyDictionary<string, string> inputs)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in inputs.OrderBy(static input => input.Key, StringComparer.Ordinal))
            {
                writer.WriteString(name, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

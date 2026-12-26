// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Geoprocessing;

namespace Honua.Server.Features.Operations;

internal static class AgentToolCallOperation
{
    public static OperationDescriptor BuildDescriptor() => new()
    {
        OperationId = McpApprovedToolCall.OperationId,
        ProviderId = ServicePublishOperation.ProviderId,
        Title = "Run an agent's tool call",
        Description = "Runs one state-changing MCP tool call an agent proposed, with its exact arguments, after a person approves it.",
        Category = "execution",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ResourceScope,
            SideEffectClass = OperationSideEffectClass.MutatesData,
            Determinism = OperationDeterminism.RuntimeDynamic,
            SupportsDryRun = false,
        },
        InputSchema = [Parameter(McpApprovedToolCall.ToolNameParameter), Parameter(McpApprovedToolCall.ArgumentsParameter)],
        OutputSchema = [],
    };

    public static (IMcpApprovedReplayTool Tool, string Arguments) Resolve(IServiceProvider services, OperationRequest request)
    {
        var toolName = Required(request, McpApprovedToolCall.ToolNameParameter);
        var arguments = Required(request, McpApprovedToolCall.ArgumentsParameter);
        var tool = services.GetServices<IMcpTool>().OfType<IMcpApprovedReplayTool>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, toolName, StringComparison.Ordinal))
            ?? throw new GeoprocessingValidationException($"'{toolName}' is not a tool whose call can be approved and replayed.");
        using var document = JsonDocument.Parse(arguments);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new GeoprocessingValidationException("The proposed tool arguments must be a JSON object.");
        }

        return (tool, arguments);
    }

    private static string Required(OperationRequest request, string name)
        => request.Parameters.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new GeoprocessingValidationException($"Required operation parameter '{name}' is missing.");

    private static OperationParameterDescriptor Parameter(string name) => new()
    {
        Name = name,
        Title = name,
        Required = true,
        Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Text },
    };
}

internal sealed class AgentToolCallExecutor(IServiceProvider services)
    : Honua.Core.Features.Operations.Abstractions.IOperationExecutor, IOperationRequestPreparer
{
    public string OperationId => McpApprovedToolCall.OperationId;

    public Task<OperationRequest> PrepareAsync(OperationRequest request, OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        var (tool, _) = AgentToolCallOperation.Resolve(services, request);
        var httpContext = services.GetService<IHttpContextAccessor>()?.HttpContext;
        if (string.IsNullOrWhiteSpace(context.ApprovedProposalId)
            && (httpContext is null || !McpApprovedToolCall.IsProposingFromTool(httpContext, tool.Name)))
        {
            throw new GeoprocessingPreconditionFailedException(
                $"{McpApprovedToolCall.OperationId} is filed only by calling {tool.Name}, which checks the call before proposing it.");
        }

        return Task.FromResult(request);
    }

    public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
    {
        _ = AgentToolCallOperation.Resolve(services, request);
        return Task.FromResult(new OperationValidation { IsValid = true, Status = "valid" });
    }

    public async Task<OperationHandle> SubmitAsync(OperationRequest request, OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.ApprovedProposalId))
        {
            throw new GeoprocessingPreconditionFailedException("An agent's tool call runs only after a person approves its proposal.");
        }

        var (tool, arguments) = AgentToolCallOperation.Resolve(services, request);
        var httpContext = services.GetService<IHttpContextAccessor>()?.HttpContext
            ?? throw new GeoprocessingPreconditionFailedException("An approved tool call needs the approving request to run.");
        var call = new ApprovedToolCall(tool, arguments, new OperationApprovalCoverage(
            context.ApprovedProposalId, context.OperationInstanceId ?? string.Empty, context.ApprovedPlanHash ?? string.Empty))
        {
            ProposerActorId = context.PrincipalId,
        };
        AgentToolCallOutcome outcome;
        try
        {
            await new AgentToolCallReplayAuthority(services, context).EnsurePermittedAsync(call, cancellationToken).ConfigureAwait(false);
            outcome = await ReplayAsync(httpContext, call, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is GeoprocessingPreconditionFailedException or GeoprocessingValidationException
            or GeoprocessingNotFoundException or GeoprocessingAuthorizationException or GeoprocessingApprovalRequiredException)
        {
            outcome = AgentToolCallOutcome.Failure(exception.Message);
        }

        return Handle(context, tool.Name, outcome);
    }

    private static async Task<AgentToolCallOutcome> ReplayAsync(HttpContext httpContext, ApprovedToolCall call,
        CancellationToken cancellationToken)
    {
        var tool = call.Tool;
        using var document = JsonDocument.Parse(call.Arguments);
        McpToolsCallResult result;
        using (McpApprovedToolCall.BeginApprovedReplay(httpContext, call.Approval, call.ProposerActorId))
        {
            result = await tool.InvokeAsync(httpContext, document.RootElement.Clone(), cancellationToken).ConfigureAwait(false);
        }

        var outcome = AgentToolCallOutcome.From(result);
        if (result.InputRequired is not null || outcome.Values.GetValueOrDefault("requiresApproval") == "true")
        {
            return outcome with
            {
                Status = OperationHandleStatus.Failed,
                Message = $"{tool.Name} asked the approving person for a further approval, so it did not run. Approve it as that person's own request.",
            };
        }

        var reportedFailure = outcome.Values.GetValueOrDefault("success") == "false";
        if (result.IsError || reportedFailure)
        {
            return outcome with
            {
                Status = OperationHandleStatus.Failed,
                Message = outcome.Message ?? outcome.Values.GetValueOrDefault("errorMessage") ?? $"{tool.Name} failed.",
            };
        }

        return outcome.ResolveNonErrorStatus(tool.Name);
    }

    private OperationHandle Handle(OperationPolicyContext context, string toolName, AgentToolCallOutcome outcome)
    {
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        return new OperationHandle
        {
            OperationInstanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}",
            OperationId = OperationId,
            CorrelationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}",
            Status = outcome.Status,
            JobId = outcome.TracksJob ? outcome.JobId : null,
            CreatedAt = now,
            UpdatedAt = now,
            Reason = outcome.Status == OperationHandleStatus.Completed ? null : outcome.Message,
            ResourceIds = outcome.Values,
            Result = new OperationResultSummary
            {
                Summary = outcome.Summary(toolName),
                Details = outcome.Values,
            },
        };
    }

    public Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
    {
        if (handle.Status is OperationHandleStatus.Queued or OperationHandleStatus.Running
            && !string.IsNullOrWhiteSpace(handle.JobId)
            && IsTrackedServicePublish(handle))
        {
            var publishExecutor = services.GetServices<Honua.Core.Features.Operations.Abstractions.IOperationExecutor>()
                .FirstOrDefault(candidate => string.Equals(candidate.OperationId, PublishResultTool.PublishOperationId, StringComparison.Ordinal));
            if (publishExecutor is not null)
            {
                return publishExecutor.GetStatusAsync(handle, cancellationToken);
            }
        }

        return Task.FromResult(new OperationStatus
        {
            OperationInstanceId = handle.OperationInstanceId,
            OperationId = handle.OperationId,
            CorrelationId = handle.CorrelationId,
            Status = handle.Status,
            JobId = handle.JobId,
            CreatedAt = handle.CreatedAt,
            UpdatedAt = handle.UpdatedAt,
            Result = handle.Result,
            Reason = handle.Reason,
        });
    }

    private static bool IsTrackedServicePublish(OperationHandle handle)
        => string.Equals(
            handle.ResourceIds.GetValueOrDefault("operationId") ?? handle.Result?.Details.GetValueOrDefault("operationId"),
            PublishResultTool.PublishOperationId,
            StringComparison.Ordinal);
}

internal sealed record ApprovedToolCall(IMcpApprovedReplayTool Tool, string Arguments, OperationApprovalCoverage Approval)
{
    public string? ProposerActorId { get; init; }
}

// The tool's structured result, flattened to its scalar fields, is what the agent reads back.
internal sealed record AgentToolCallOutcome(IReadOnlyDictionary<string, string> Values, string? Message)
{
    private const int MaxReportedRowErrors = 5;

    private const int MaxReportedTextLength = 2000;

    public OperationHandleStatus Status { get; init; } = OperationHandleStatus.Completed;

    public bool Failed => Status == OperationHandleStatus.Failed;

    public string? JobId { get; init; }

    public bool TracksJob => Status is OperationHandleStatus.Queued or OperationHandleStatus.Running
        && !string.IsNullOrWhiteSpace(JobId);

    public static AgentToolCallOutcome Failure(string message)
        => new(new Dictionary<string, string>(StringComparer.Ordinal), message) { Status = OperationHandleStatus.Failed };

    public static AgentToolCallOutcome From(McpToolsCallResult result)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (result.StructuredContent is not { ValueKind: JsonValueKind.Object } structured)
        {
            return new AgentToolCallOutcome(values, null);
        }

        AddScalars(values, structured);
        if (structured.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            AddScalars(values, details);
        }

        AddWarnings(values, structured);
        AddRowErrors(values, structured);
        return new AgentToolCallOutcome(values, values.GetValueOrDefault("message"))
        {
            JobId = values.GetValueOrDefault("jobId"),
        };
    }

    public AgentToolCallOutcome ResolveNonErrorStatus(string toolName)
    {
        if (!Values.TryGetValue("status", out var statusText)
            || !Enum.TryParse<OperationHandleStatus>(statusText, ignoreCase: true, out var reported))
        {
            return this;
        }

        return reported switch
        {
            OperationHandleStatus.Completed => this,
            OperationHandleStatus.Queued or OperationHandleStatus.Running when !string.IsNullOrWhiteSpace(JobId) =>
                this with { Status = reported },
            OperationHandleStatus.Queued or OperationHandleStatus.Running =>
                this with
                {
                    Status = OperationHandleStatus.Indeterminate,
                    Message = Message ?? $"{toolName} reported {reported} without a job id; check the affected resources before retrying.",
                },
            OperationHandleStatus.Indeterminate =>
                this with
                {
                    Status = OperationHandleStatus.Indeterminate,
                    Message = Message ?? $"{toolName} ended with an unknown outcome; check the affected resources before retrying.",
                },
            OperationHandleStatus.Failed or OperationHandleStatus.Denied
                or OperationHandleStatus.Cancelled or OperationHandleStatus.Rejected
                or OperationHandleStatus.DryRunRequired =>
                this with
                {
                    Status = reported,
                    Message = Message ?? Values.GetValueOrDefault("errorMessage") ?? $"{toolName} ended as {reported}.",
                },
            _ => this,
        };
    }

    public string Summary(string toolName) => Status switch
    {
        OperationHandleStatus.Completed => CompletionSummary(toolName),
        OperationHandleStatus.Queued or OperationHandleStatus.Running => $"Queued {toolName} (job {JobId}).",
        OperationHandleStatus.Indeterminate => $"{toolName} ended with an unknown outcome: {Message}",
        _ => $"{toolName} did not run: {Message}",
    };

    public string CompletionSummary(string toolName)
    {
        var warnings = Values.GetValueOrDefault("warningCount") ?? "0";
        var rowErrors = Values.GetValueOrDefault("rowErrorCount") ?? "0";
        return warnings == "0" && rowErrors == "0"
            ? $"Ran {toolName}."
            : $"Ran {toolName} with {warnings} warning(s) and {rowErrors} row error(s).";
    }

    private static void AddWarnings(Dictionary<string, string> values, JsonElement structured)
    {
        if (!structured.TryGetProperty("warnings", out var warnings) || warnings.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var texts = warnings.EnumerateArray()
            .Where(static warning => warning.ValueKind == JsonValueKind.String)
            .Select(static warning => warning.GetString()!)
            .ToArray();
        values.TryAdd("warningCount", texts.Length.ToString(CultureInfo.InvariantCulture));
        if (texts.Length > 0)
        {
            values["warnings"] = Bounded(string.Join(" | ", texts));
        }
    }

    private static void AddRowErrors(Dictionary<string, string> values, JsonElement structured)
    {
        if (!structured.TryGetProperty("rowErrors", out var rowErrors) || rowErrors.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var count = rowErrors.GetArrayLength();
        values.TryAdd("rowErrorCount", count.ToString(CultureInfo.InvariantCulture));
        if (count > 0)
        {
            values["rowErrors"] = BoundedJsonArray(rowErrors.EnumerateArray().Take(MaxReportedRowErrors));
        }
    }

    // Keeps whole items only, so the sample stays a valid JSON array within the length bound.
    private static string BoundedJsonArray(IEnumerable<JsonElement> items)
    {
        var kept = new List<string>();
        var length = 2;
        foreach (var raw in items.Select(static item => item.GetRawText()))
        {
            var added = raw.Length + (kept.Count > 0 ? 1 : 0);
            if (length + added > MaxReportedTextLength)
            {
                break;
            }

            kept.Add(raw);
            length += added;
        }

        return $"[{string.Join(',', kept)}]";
    }

    private static string Bounded(string text)
        => text.Length <= MaxReportedTextLength ? text : string.Concat(text.AsSpan(0, MaxReportedTextLength - 1), "\u2026");

    private static void AddScalars(Dictionary<string, string> values, JsonElement source)
    {
        foreach (var property in source.EnumerateObject())
        {
            if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                values.TryAdd(property.Name, property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()!
                    : property.Value.GetRawText());
            }
        }
    }
}

internal sealed class AgentToolCallApprovalMapper(IServiceProvider services) : IOperationApprovalRequestMapper
{
    public string OperationId => McpApprovedToolCall.OperationId;

    public OperationGatewayRequest Map(OperationApprovalRequestContext input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Descriptor.OperationId != OperationId || input.Request.OperationId != OperationId)
        {
            throw new ArgumentException($"The mapper only accepts {OperationId} requests.", nameof(input));
        }

        var context = input.Context;
        var (tool, arguments) = AgentToolCallOperation.Resolve(services, input.Request);
        var payload = new AgentToolCallApprovalPayload
        {
            ToolName = tool.Name,
            Arguments = arguments,
            TenantId = context.TenantId,
            SchemaName = context.SchemaName,
        };
        var description = McpApprovedToolCall.Describe(tool, arguments);
        var serialized = JsonSerializer.Serialize(payload, AgentToolCallApprovalJsonContext.Default.AgentToolCallApprovalPayload);
        return new OperationGatewayRequest
        {
            OperationInstanceId = context.OperationInstanceId,
            OperationId = OperationId,
            Kind = description.Kind,
            RequestedBy = context.PrincipalId,
            Reason = input.Decision.Reason,
            CorrelationId = context.CorrelationId,
            ExecutionPayload = serialized,
            Plan = new OperationProposalPlan
            {
                Summary = description.Summary,
                Diff = [$"tool: {payload.ToolName}", ProposalInlineData.ArgumentsLine(payload.Arguments)],
                RiskLevel = ProposalRiskLevel.Medium,
                ExecutionPayload = serialized,
            },
        };
    }

    public OperationApprovalReplayMapping MapReplay(OperationGatewayRequest request)
    {
        var payload = JsonSerializer.Deserialize(request.Plan?.ExecutionPayload
            ?? throw new InvalidOperationException("The agent tool call replay payload is unavailable."),
            AgentToolCallApprovalJsonContext.Default.AgentToolCallApprovalPayload)
            ?? throw new InvalidOperationException("The agent tool call replay payload is invalid.");
        return new OperationApprovalReplayMapping
        {
            Request = new OperationRequest
            {
                OperationId = OperationId,
                Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [McpApprovedToolCall.ToolNameParameter] = payload.ToolName,
                    [McpApprovedToolCall.ArgumentsParameter] = payload.Arguments,
                },
            },
            TenantId = payload.TenantId,
            SchemaName = payload.SchemaName,
        };
    }
}

internal sealed record AgentToolCallApprovalPayload
{
    public string ToolName { get; init; } = string.Empty;
    public string Arguments { get; init; } = "{}";
    public string? TenantId { get; init; }
    public string? SchemaName { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentToolCallApprovalPayload))]
internal sealed partial class AgentToolCallApprovalJsonContext : JsonSerializerContext;

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Operations;

internal static class WorkflowRollbackOperations
{
    public const string Deploy = "control-plane.deploy.rollback";
    public const string CoordinatedRelease = "control-plane.coordinated-release.rollback";
    public const string TargetOperationId = "targetOperationId";
    public const string Reason = "reason";
    internal const string WorkflowOperationId = "workflowOperationId";
    public const string ApprovedDataAffecting = "approvedDataAffecting";
    public const string ApprovedRequiresApproval = "approvedRequiresApproval";
    internal const string PlatformAuthorityActorPin = "_platformAuthorityActor";

    public static IReadOnlyList<IOperationDescriptor> BuildDescriptors() =>
    [
        Build(Deploy, "Roll back deploy workflow"),
        Build(CoordinatedRelease, "Roll back coordinated release workflow"),
    ];

    private static OperationDescriptor Build(string operationId, string title) => new()
    {
        OperationId = operationId,
        ProviderId = ServicePublishOperation.ProviderId,
        Title = title,
        Description = "Requests workflow rollback through the canonical durable operation runtime.",
        Category = "control-plane",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.DeploymentScope,
            SideEffectClass = OperationSideEffectClass.DestroysState,
            Determinism = OperationDeterminism.RuntimeDynamic,
            SupportsDryRun = false,
        },
        InputSchema = BuildInputSchema(operationId),
        OutputSchema = [],
    };

    private static List<OperationParameterDescriptor> BuildInputSchema(string operationId)
    {
        var parameters = new List<OperationParameterDescriptor>
        {
            new()
            {
                Name = TargetOperationId,
                Title = "Target workflow operation id",
                Required = true,
                Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Text },
            },
        };
        if (string.Equals(operationId, Deploy, StringComparison.Ordinal))
        {
            parameters.Add(new OperationParameterDescriptor
            {
                Name = ApprovedDataAffecting,
                Title = "Approved rollback data-affecting classification",
                Required = true,
                Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Flag },
            });
            parameters.Add(new OperationParameterDescriptor
            {
                Name = ApprovedRequiresApproval,
                Title = "Approved rollback explicit-approval classification",
                Required = true,
                Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Flag },
            });
        }

        return parameters;
    }

    public static string? ScopeIdempotencyKey(string? idempotencyKey, string targetOperationId)
        => string.IsNullOrWhiteSpace(idempotencyKey)
            ? null
            : $"{targetOperationId.Length}:{targetOperationId}:{idempotencyKey}";

    public static bool IsNotFound(OperationHandle handle)
        => handle.Status == OperationHandleStatus.Failed
            && handle.Result?.Details.TryGetValue("errorKind", out var errorKind) == true
            && string.Equals(errorKind, "not-found", StringComparison.Ordinal);

    public static bool IsConflict(OperationHandle handle)
        => handle.Status == OperationHandleStatus.Failed
            && handle.Result?.Details.TryGetValue("errorKind", out var errorKind) == true
            && string.Equals(errorKind, "conflict", StringComparison.Ordinal);

    // The rollback reached its workflow, whose live record tells the caller more than the operation status does.
    public static bool ReachedWorkflow(OperationHandle handle)
        => handle.Status is OperationHandleStatus.Completed or OperationHandleStatus.Queued
                or OperationHandleStatus.Running or OperationHandleStatus.Failed
            && handle.ResourceIds.ContainsKey(WorkflowOperationId);
}

internal abstract class WorkflowRollbackOperationExecutor(IServiceProvider services, TimeProvider clock)
    : IOperationExecutor, IOperationRequestPreparer
{
    protected IServiceProvider Services { get; } = services;
    protected TimeProvider Clock { get; } = clock;
    public abstract string OperationId { get; }

    public Task<OperationRequest> PrepareAsync(
        OperationRequest request,
        OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(request.OperationId, OperationId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Workflow rollback operation identity mismatch.", nameof(request));
        }

        var tenantOptions = Services.GetService<IOptions<TenantContextOptions>>()?.Value;
        var principal = Services.GetService<IHttpContextAccessor>()?.HttpContext?.User;
        if (string.IsNullOrWhiteSpace(context.ApprovedProposalId))
        {
            if (request.Parameters.ContainsKey(WorkflowRollbackOperations.PlatformAuthorityActorPin))
            {
                throw new ArgumentException("Caller-supplied rollback authority pins are forbidden.", nameof(request));
            }

            EnsurePlatformAuthority(principal, tenantOptions);
            if (string.IsNullOrWhiteSpace(context.PrincipalId))
            {
                throw new UnauthorizedAccessException(PlatformDeployAuthority.DenialMessage);
            }

            var parameters = new Dictionary<string, string?>(request.Parameters, StringComparer.Ordinal)
            {
                [WorkflowRollbackOperations.PlatformAuthorityActorPin] = context.PrincipalId,
            };
            return Task.FromResult(request with { Parameters = parameters });
        }

        if (principal is not null && !PlatformDeployAuthority.IsAuthorized(principal, tenantOptions))
        {
            throw new UnauthorizedAccessException(PlatformDeployAuthority.DenialMessage);
        }

        if (!request.Parameters.TryGetValue(WorkflowRollbackOperations.PlatformAuthorityActorPin, out var verifiedActor)
            || string.IsNullOrWhiteSpace(verifiedActor)
            || !string.Equals(verifiedActor, context.PrincipalId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(PlatformDeployAuthority.DenialMessage);
        }

        return Task.FromResult(request);
    }

    private static void EnsurePlatformAuthority(System.Security.Claims.ClaimsPrincipal? principal, TenantContextOptions? tenantOptions)
    {
        if (!IsPlatformAuthorityAllowed(principal, tenantOptions))
        {
            throw new UnauthorizedAccessException(PlatformDeployAuthority.DenialMessage);
        }
    }

    private static bool IsPlatformAuthorityAllowed(System.Security.Claims.ClaimsPrincipal? principal, TenantContextOptions? tenantOptions)
        => principal is not null
            ? PlatformDeployAuthority.IsAuthorized(principal, tenantOptions)
            : tenantOptions?.Enabled != true;

    public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
    {
        _ = Required(request, WorkflowRollbackOperations.TargetOperationId);
        ValidateAdditionalParameters(request);
        return Task.FromResult(new OperationValidation { IsValid = true, Status = "valid" });
    }

    public async Task<OperationHandle> SubmitAsync(
        OperationRequest request,
        OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        var targetId = Required(request, WorkflowRollbackOperations.TargetOperationId);

        // Deploy targets and coordinated releases are platform resources. Every submission
        // surface (the REST wrappers, /api/v1/operations/{id}/submit, MCP and approval replay)
        // reaches this executor, so the platform authority boundary is enforced here rather
        // than only in the hand-authored REST handlers.
        var principal = Services.GetService<IHttpContextAccessor>()?.HttpContext?.User;
        var tenantOptions = Services.GetService<IOptions<TenantContextOptions>>()?.Value;
        if (!IsPlatformAuthorityAllowed(principal, tenantOptions))
        {
            return CreatePlatformAuthorityDeniedHandle(context, targetId);
        }

        WorkflowOperationRecord? result = null;
        string? errorKind = null;
        string? failureReason = null;
        try
        {
            result = await RollbackAsync(request, context, targetId, cancellationToken).ConfigureAwait(false);
        }
        catch (ResourceConflictException ex)
        {
            errorKind = "conflict";
            failureReason = ex.Message;
        }

        var now = Clock.GetUtcNow();
        var handle = new OperationHandle
        {
            OperationInstanceId = context.OperationInstanceId
                ?? throw new InvalidOperationException("Workflow rollback requires a canonical operation instance."),
            OperationId = OperationId,
            CorrelationId = context.CorrelationId
                ?? throw new InvalidOperationException("Workflow rollback requires a canonical correlation identity."),
            Status = OperationHandleStatus.Failed,
            CreatedAt = now,
            UpdatedAt = now,
        };
        if (result is null)
        {
            var reason = failureReason ?? $"Workflow operation '{targetId}' was not found.";
            return handle with { Reason = reason, Result = Summary(reason, "errorKind", errorKind ?? "not-found") };
        }

        var outcome = RollbackOutcome.Of(result);
        return handle with
        {
            Status = outcome.Status,
            JobId = result.OperationId,
            Reason = outcome.Reason,
            ResourceIds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [WorkflowRollbackOperations.WorkflowOperationId] = result.OperationId,
            },
            Result = Summary(outcome.Summary, "workflowStatus", result.Status.ToString()),
        };
    }

    public async Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var current = OperationStatusProjection.FromHandle(handle);
        if (handle.Status is not (OperationHandleStatus.Queued or OperationHandleStatus.Running)
            || string.IsNullOrWhiteSpace(handle.JobId))
        {
            return current;
        }

        var workflow = await GetWorkflowAsync(handle.JobId, cancellationToken).ConfigureAwait(false);
        if (workflow is null)
        {
            var reason = $"Workflow operation '{handle.JobId}' is no longer recorded, so the outcome of its rollback is unknown.";
            return current with
            {
                Status = OperationHandleStatus.Indeterminate,
                Reason = reason,
                Result = Summary(reason, "errorKind", "not-found"),
            };
        }

        var outcome = RollbackOutcome.Of(workflow);
        return current with
        {
            Status = outcome.Status,
            Reason = outcome.Reason,
            UpdatedAt = workflow.UpdatedAt,
            Result = Summary(outcome.Summary, "workflowStatus", workflow.Status.ToString()),
        };
    }

    private static OperationResultSummary Summary(string summary, string detail, string value) => new()
    {
        Summary = summary,
        Details = new Dictionary<string, string>(StringComparer.Ordinal) { [detail] = value },
    };

    private sealed record RollbackOutcome(OperationHandleStatus Status, string Summary, string? Reason)
    {
        // A requested rollback only ever ends rolled back, failed or waiting for an operator, so a workflow
        // in any other state is not being rolled back.
        public static RollbackOutcome Of(WorkflowOperationRecord workflow) => workflow.Status switch
        {
            WorkflowOperationStatus.RolledBack => new(
                OperationHandleStatus.Completed, $"Workflow operation '{workflow.OperationId}' was rolled back.", null),
            WorkflowOperationStatus.RollbackRequested => new(
                OperationHandleStatus.Queued, $"Rollback requested for workflow operation '{workflow.OperationId}'.", null),
            WorkflowOperationStatus.ManualInterventionRequired or WorkflowOperationStatus.Failed => NotRolledBack(
                workflow.ErrorMessage ?? workflow.CurrentPhase
                    ?? $"Workflow operation '{workflow.OperationId}' ended as {workflow.Status}."),
            _ => NotRolledBack(
                $"Workflow operation '{workflow.OperationId}' is {workflow.Status}; its rollback was not recorded. Request it again."),
        };

        private static RollbackOutcome NotRolledBack(string reason) => new(OperationHandleStatus.Failed, reason, reason);
    }

    private OperationHandle CreatePlatformAuthorityDeniedHandle(OperationPolicyContext context, string targetId)
    {
        var now = Clock.GetUtcNow();
        return new OperationHandle
        {
            OperationInstanceId = context.OperationInstanceId
                ?? throw new InvalidOperationException("Workflow rollback requires a canonical operation instance."),
            OperationId = OperationId,
            CorrelationId = context.CorrelationId
                ?? throw new InvalidOperationException("Workflow rollback requires a canonical correlation identity."),
            Status = OperationHandleStatus.Denied,
            CreatedAt = now,
            UpdatedAt = now,
            Reason = PlatformDeployAuthority.DenialMessage,
            ResourceIds = new Dictionary<string, string>(StringComparer.Ordinal),
            Result = new OperationResultSummary
            {
                Summary = $"Rollback of workflow operation '{targetId}' was denied.",
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["errorKind"] = PlatformDeployAuthority.DenialCode,
                },
            },
        };
    }

    protected abstract Task<WorkflowOperationRecord?> RollbackAsync(
        OperationRequest request,
        OperationPolicyContext context,
        string targetOperationId,
        CancellationToken cancellationToken);

    protected abstract Task<WorkflowOperationRecord?> GetWorkflowAsync(string workflowOperationId, CancellationToken cancellationToken);

    protected virtual void ValidateAdditionalParameters(OperationRequest request)
    {
    }

    protected static string Required(OperationRequest request, string name)
        => request.Parameters.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"Required parameter '{name}' is missing.", nameof(request));

    protected static string? Optional(OperationRequest request, string name)
        => request.Parameters.TryGetValue(name, out var value) ? value : null;

}

internal sealed class DeployRollbackOperationExecutor(
    IServiceProvider services,
    TimeProvider clock) : WorkflowRollbackOperationExecutor(services, clock)
{
    public override string OperationId => WorkflowRollbackOperations.Deploy;

    protected override void ValidateAdditionalParameters(OperationRequest request)
    {
        _ = RequiredBoolean(request, WorkflowRollbackOperations.ApprovedDataAffecting);
        _ = RequiredBoolean(request, WorkflowRollbackOperations.ApprovedRequiresApproval);
    }

    protected override async Task<WorkflowOperationRecord?> RollbackAsync(
        OperationRequest request,
        OperationPolicyContext context,
        string targetOperationId,
        CancellationToken cancellationToken)
    {
        var rollback = new RollbackRequest(
            targetOperationId,
            context.PrincipalId,
            Optional(request, WorkflowRollbackOperations.Reason))
        {
            ApprovedMetadataReleaseIsDataAffecting = RequiredBoolean(request, WorkflowRollbackOperations.ApprovedDataAffecting),
            ApprovedMetadataReleaseRequiresApproval = RequiredBoolean(request, WorkflowRollbackOperations.ApprovedRequiresApproval)
        };
        return await Services.GetRequiredService<DeployWorkflowService>().RequestRollbackAsync(rollback, cancellationToken).ConfigureAwait(false);
    }

    protected override Task<WorkflowOperationRecord?> GetWorkflowAsync(string workflowOperationId, CancellationToken cancellationToken)
        => Services.GetRequiredService<DeployWorkflowService>().GetAsync(workflowOperationId, cancellationToken);

    private static bool RequiredBoolean(OperationRequest request, string name)
        => bool.TryParse(Required(request, name), out var value)
            ? value
            : throw new ArgumentException($"Required parameter '{name}' must be a boolean.", nameof(request));
}

internal sealed class CoordinatedReleaseRollbackOperationExecutor(
    IServiceProvider services,
    TimeProvider clock) : WorkflowRollbackOperationExecutor(services, clock)
{
    public override string OperationId => WorkflowRollbackOperations.CoordinatedRelease;

    protected override Task<WorkflowOperationRecord?> RollbackAsync(
        OperationRequest request,
        OperationPolicyContext context,
        string targetOperationId,
        CancellationToken cancellationToken) => Services.GetRequiredService<CoordinatedReleaseControlService>().RequestRollbackAsync(
            targetOperationId,
            context.PrincipalId,
            Optional(request, WorkflowRollbackOperations.Reason),
            cancellationToken);

    protected override Task<WorkflowOperationRecord?> GetWorkflowAsync(string workflowOperationId, CancellationToken cancellationToken)
        => Services.GetRequiredService<CoordinatedReleaseControlService>().GetAsync(workflowOperationId, cancellationToken);
}

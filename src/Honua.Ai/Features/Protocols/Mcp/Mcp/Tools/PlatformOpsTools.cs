// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Security.Claims;
using Honua.Ai.Protocols.Mcp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class PlatformReleaseStatusTool(ILogger<PlatformReleaseStatusTool> logger) : IMcpTool
{
    public const string ToolName = "honua_platform_release_status";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Platform release status",
        Description =
            "platform_release / server_upgrade status: desired artifacts, live Compose image digests/server "
            + "versions, skew or unavailable readback. Distinct from hosted-content deployments.",
        InputSchema = McpPlatformOpsSchemas.PlatformReleaseStatusInputSchema,
        OutputSchema = McpPlatformOpsSchemas.PlatformReleaseStatusOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Platform release status")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetPlatformReleaseStatus");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);
        McpToolHelpers.EnsureNoArguments(arguments);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var payload = await ResolveReader(httpContext)
            .GetPlatformReleaseStatusAsync(principal, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Platform-release status returned in structuredContent.");
    }

    private static IMcpPlatformOpsReader ResolveReader(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<IMcpPlatformOpsReader>();
}

internal sealed class DeployOperationsTool(ILogger<DeployOperationsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_deploy_operations";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Deploy operations",
        Description =
            "Read-only deterministic platform_release / server_upgrade deploy-operation read. "
            + "Omit operationId to list newest-first operations; provide operationId to fetch one.",
        InputSchema = McpPlatformOpsSchemas.DeployOperationsInputSchema,
        OutputSchema = McpPlatformOpsSchemas.DeployOperationsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Deploy operations")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetDeployOperations");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseOptionalArguments(
            arguments,
            McpJsonContext.Default.McpDeployOperationsArgument);
        argument.Status = McpApprovalStatus.Normalize(argument.Status);

        var payload = await ResolveReader(httpContext)
            .GetDeployOperationsAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Deploy operations returned in structuredContent.");
    }

    private static IMcpPlatformOpsReader ResolveReader(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<IMcpPlatformOpsReader>();
}

internal sealed class SupportedOperationKindsTool(ILogger<SupportedOperationKindsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_supported_operation_kinds";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolOutputTrust OutputTrust => McpToolOutputTrust.TrustedSystem;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Supported operation kinds",
        Description =
            "Read-only discovery of stable operation-kind identifiers backed by executors registered "
            + "in the live operation gateway. Proposal tools for unlisted kinds fail closed.",
        InputSchema = McpPlatformOpsSchemas.SupportedOperationKindsInputSchema,
        OutputSchema = McpPlatformOpsSchemas.SupportedOperationKindsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Supported operation kinds")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetSupportedOperationKinds");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);
        McpToolHelpers.EnsureNoArguments(arguments);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var output = await httpContext.RequestServices
            .GetRequiredService<IMcpPlatformOpsReader>()
            .GetSupportedOperationKindsAsync(principal, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessResult(
            output,
            McpJsonContext.Default.McpSupportedOperationKindsOutput);
    }
}

internal sealed class ProposeRollbackTool(ILogger<ProposeRollbackTool> logger) : IMcpTool
{
    public const string ToolName = "honua_propose_rollback";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ProposesChange;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Propose rollback",
        Description =
            "Propose a platform rollback by routing OperationClass.Deploy through the operation gateway "
            + "with a new forward deploy to a prior revision. This is not an in-flight deploy abort/undo, "
            + "and no approve, submit, promote, or reject action is exposed to agents.",
        InputSchema = McpPlatformOpsSchemas.ProposeRollbackInputSchema,
        OutputSchema = McpToolOutputSchemas.ProposeOperationOutputSchema,
        Annotations = McpToolAnnotationSets.Write("Propose rollback", destructive: false, idempotent: true)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ProposeRollback");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseArguments(
            arguments,
            McpJsonContext.Default.McpProposeRollbackArgument);
        var output = await ResolveReader(httpContext)
            .ProposeRollbackAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return PlatformProposalResult.From(output);
    }

    private static IMcpPlatformOpsReader ResolveReader(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<IMcpPlatformOpsReader>();
}

internal static class PlatformProposalResult
{
    // A call that filed nothing and changed nothing is an error result, whichever refusal the reader reported.
    public static McpToolsCallResult From(McpProposeOperationOutput output)
    {
        var result = McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpProposeOperationOutput);
        result.IsError = output.Outcome is not ("ProposalCreated" or "planned" or "completed" or "partial" or "Executed" or "Indeterminate");
        return result;
    }
}

internal abstract class GovernedPlatformMutationTool<TArgument>(ILogger logger) : IMcpTool where TArgument : class
{
    public abstract string Name { get; }
    protected abstract string Title { get; }
    protected abstract string Description { get; }
    protected abstract JsonElement InputSchema { get; }
    protected abstract JsonTypeInfo<TArgument> ArgumentTypeInfo { get; }
    protected abstract Task<McpProposeOperationOutput> ProposeAsync(IMcpPlatformOpsReader reader, ClaimsPrincipal principal, TArgument argument, CancellationToken cancellationToken);

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ProposesChange;

    public McpToolDescriptor Describe() => new()
    {
        Name = Name,
        Title = Title,
        Description = Description,
        InputSchema = InputSchema,
        OutputSchema = McpToolOutputSchemas.ProposeOperationOutputSchema,
        Annotations = McpToolAnnotationSets.Write(Title, destructive: false, idempotent: true)
    };

    public async Task<McpToolsCallResult> InvokeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity(Name);
        McpLog.ToolInvoked(logger, Name, WorkflowFamily);
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseArguments(arguments, ArgumentTypeInfo);
        var output = await ProposeAsync(httpContext.RequestServices.GetRequiredService<IMcpPlatformOpsReader>(), principal, argument, cancellationToken).ConfigureAwait(false);
        return PlatformProposalResult.From(output);
    }
}

internal sealed class ProposeFindingTool(ILogger<ProposeFindingTool> logger) : GovernedPlatformMutationTool<McpProposeFindingArgument>(logger)
{
    public const string ToolName = "honua_propose_finding";
    public override string Name => ToolName;
    protected override string Title => "Propose finding remediation";
    protected override string Description => "Seal the deterministic recommended action for an active finding as a governed proposal.";
    protected override JsonElement InputSchema => McpPlatformOpsSchemas.ProposeFindingInputSchema;
    protected override JsonTypeInfo<McpProposeFindingArgument> ArgumentTypeInfo => McpJsonContext.Default.McpProposeFindingArgument;
    protected override Task<McpProposeOperationOutput> ProposeAsync(IMcpPlatformOpsReader reader, ClaimsPrincipal principal, McpProposeFindingArgument argument, CancellationToken cancellationToken) => reader.ProposeFindingAsync(principal, argument, cancellationToken);
}

internal sealed class ProposeDeployPlanTool(ILogger<ProposeDeployPlanTool> logger) : GovernedPlatformMutationTool<McpDeployPlanArgument>(logger)
{
    public const string ToolName = "honua_propose_deploy_plan";
    public override string Name => ToolName;
    protected override string Title => "Preview deploy plan";
    protected override string Description => "Read-only preview of a deploy plan for a target and desired revision. Does not create a proposal or mutate state; use honua_propose_deploy_operation or honua_propose_platform_release_convergence to file a governed proposal.";
    protected override JsonElement InputSchema => McpPlatformOpsSchemas.DeployPlanInputSchema;
    protected override JsonTypeInfo<McpDeployPlanArgument> ArgumentTypeInfo => McpJsonContext.Default.McpDeployPlanArgument;
    protected override Task<McpProposeOperationOutput> ProposeAsync(IMcpPlatformOpsReader reader, ClaimsPrincipal principal, McpDeployPlanArgument argument, CancellationToken cancellationToken) => reader.ProposeDeployPlanAsync(principal, argument, cancellationToken);
}

internal sealed class ProposeDeployOperationTool(ILogger<ProposeDeployOperationTool> logger) : GovernedPlatformMutationTool<McpDeployMutationArgument>(logger)
{
    public const string ToolName = "honua_propose_deploy_operation";
    public override string Name => ToolName;
    protected override string Title => "Propose deploy operation";
    protected override string Description => "Seal a schema-closed deploy operation as a governed proposal.";
    protected override JsonElement InputSchema => McpPlatformOpsSchemas.DeployMutationInputSchema;
    protected override JsonTypeInfo<McpDeployMutationArgument> ArgumentTypeInfo => McpJsonContext.Default.McpDeployMutationArgument;
    protected override Task<McpProposeOperationOutput> ProposeAsync(IMcpPlatformOpsReader reader, ClaimsPrincipal principal, McpDeployMutationArgument argument, CancellationToken cancellationToken) => reader.ProposeDeployOperationAsync(principal, argument, cancellationToken);
}

internal sealed class ProposeMetadataReleaseTool(ILogger<ProposeMetadataReleaseTool> logger) : GovernedPlatformMutationTool<McpMetadataReleaseMutationArgument>(logger)
{
    public const string ToolName = "honua_propose_metadata_release";
    public override string Name => ToolName;
    protected override string Title => "Propose metadata release";
    protected override string Description => "Seal a schema-closed metadata-release creation as a governed proposal.";
    protected override JsonElement InputSchema => McpPlatformOpsSchemas.MetadataReleaseMutationInputSchema;
    protected override JsonTypeInfo<McpMetadataReleaseMutationArgument> ArgumentTypeInfo => McpJsonContext.Default.McpMetadataReleaseMutationArgument;
    protected override Task<McpProposeOperationOutput> ProposeAsync(IMcpPlatformOpsReader reader, ClaimsPrincipal principal, McpMetadataReleaseMutationArgument argument, CancellationToken cancellationToken) => reader.ProposeMetadataReleaseAsync(principal, argument, cancellationToken);
}

internal sealed class ProposePlatformReleaseConvergenceTool(ILogger<ProposePlatformReleaseConvergenceTool> logger) : GovernedPlatformMutationTool<McpPlatformReleaseConvergenceArgument>(logger)
{
    public const string ToolName = "honua_propose_platform_release_convergence";
    public override string Name => ToolName;
    protected override string Title => "Propose platform release convergence";
    protected override string Description => "Seal convergence to the server-declared platform release as a governed proposal.";
    protected override JsonElement InputSchema => McpPlatformOpsSchemas.PlatformReleaseConvergenceInputSchema;
    protected override JsonTypeInfo<McpPlatformReleaseConvergenceArgument> ArgumentTypeInfo => McpJsonContext.Default.McpPlatformReleaseConvergenceArgument;
    protected override Task<McpProposeOperationOutput> ProposeAsync(IMcpPlatformOpsReader reader, ClaimsPrincipal principal, McpPlatformReleaseConvergenceArgument argument, CancellationToken cancellationToken) => reader.ProposePlatformReleaseConvergenceAsync(principal, argument, cancellationToken);
}

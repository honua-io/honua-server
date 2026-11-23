// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Mrtr;
using System.Globalization;
using System.Security.Claims;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;

namespace Honua.Ai.Protocols.Mcp.MapTools;

internal sealed class ApplyStylePresetTool : IMcpTool, IMcpInputRequiredTool
{
    public const string ToolName = "honua_apply_style_preset";

    private const string ToolDescription =
        "Apply a named style preset (a reusable catalog styleId) as a published layer's primary/default style, addressed by serviceId/serviceLayerIndex. "
        + "The preset must already exist in the style catalog — discover the valid presets with honua_get_style (omit styleId to list them); an unknown preset is rejected and the valid presets are named. "
        + "The applied style persists through the canonical OGC API - Styles pipeline (styleId-keyed catalog + Metadata v2 graph), so a subsequent honua_render_map for the layer resolves the new style. "
        + "Requires admin write authorization and passes through operator approval and operation policy; approval-required calls do not change the layer. "
        + "Set dryRun=true to validate a preset application without changing metadata; a successful preview returns applied=false. "
        + "The result carries the canonical style.apply-preset operation handle (operationId, operationInstanceId, correlationId, auditId), in the same shape as honua_publish_service. "
        + "It authors presentation metadata only and never edits feature records. Re-applying the same preset is a no-op (idempotent). "
        + "Styled-map arc: query/analyze -> honua_publish_result (analysis result -> serviceId/serviceLayerIndex) -> honua_apply_style_preset -> honua_render_map.";

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<ApplyStylePresetTool> _logger;

    public ApplyStylePresetTool(IGeoprocessingJobService jobService, ILogger<ApplyStylePresetTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public bool Resumes(McpRequestStateKind kind) => kind == McpRequestStateKind.Approval;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Execution;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Apply style preset",
        Description = ToolDescription,
        InputSchema = MapToolSchemas.ApplyStylePresetArgumentSchema,
        OutputSchema = McpToolOutputSchemas.ApplyStylePresetOutputSchema,
        // Write tool: it re-points the layer's primary style binding (authoring
        // presentation metadata) rather than destroying data, and re-applying the
        // same preset yields the same binding — non-destructive and idempotent.
        Annotations = McpToolAnnotationSets.Write("Apply style preset", destructive: false, idempotent: true)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ApplyStylePreset");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.PublishedService, OperatorOperation.Publish, cancellationToken)
            .ConfigureAwait(false);
        var gate = httpContext.RequestServices.GetService<OperatorApprovalGate>()
            ?? throw new GeoprocessingStoreUnavailableException("The operator approval runtime is not available on this server.");
        var invoker = httpContext.RequestServices.GetService<IOperationInvoker>()
            ?? throw new GeoprocessingStoreUnavailableException("The style operation runtime is not available on this server.");
        _ = httpContext.RequestServices.GetService<IMetadataV2StyleGraphSync>()
            ?? throw new GeoprocessingStoreUnavailableException("The style metadata reconciliation service is not available on this server.");
        var authorization = await OperationAdminAuthorization.EvaluateAsync(
            httpContext, principal, OperationSideEffectClass.MutatesMetadata, cancellationToken).ConfigureAwait(false);
        if (!authorization.IsAuthorized)
        {
            throw new GeoprocessingAuthorizationException(requiresAuthentication: false);
        }

        var resumed = await ApprovalContinuation.TryResumeAsync(
            httpContext,
            new ApprovalRequester("style.apply-preset", McpAuthorizationHelper.ResolveActorId(principal))
            {
                OnCompleted = async (operation, token) =>
                {
                    var input = McpToolHelpers.ParseArguments(arguments, MapToolJsonContext.Default.McpApplyStylePresetArgument);
                    var catalog = httpContext.RequestServices.GetRequiredService<IStyleCatalog>();
                    var preset = await catalog.GetStyleAsync(input.StyleId!.Trim(), token).ConfigureAwait(false)
                        ?? throw new GeoprocessingNotFoundException("The applied style preset is no longer available.");
                    var graph = await httpContext.RequestServices.GetRequiredService<IMetadataV2GraphProvider>()
                        .GetCurrentAsync(token).ConfigureAwait(false);
                    var layer = await MapToolLayerResolver.ResolveForReadAsync(
                        httpContext, graph, input.ServiceId, input.ServiceLayerIndex, AuthorizationOperation.Admin, token)
                        .ConfigureAwait(false);
                    return CompletedResult(operation, new(input, layer.Service.Metadata.Id, preset));
                }
            }, cancellationToken).ConfigureAwait(false);
        if (resumed is not null)
        {
            return resumed;
        }

        var approval = gate.CheckApproval(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Catalog,
            Operation = OperatorOperation.Publish,
        });
        var argument = McpToolHelpers.ParseArguments(arguments, MapToolJsonContext.Default.McpApplyStylePresetArgument);

        if (string.IsNullOrWhiteSpace(argument.StyleId))
        {
            throw new GeoprocessingValidationException("'styleId' is required and must name a style preset.");
        }

        var styleCatalog = httpContext.RequestServices.GetService<IStyleCatalog>()
            ?? throw new GeoprocessingStoreUnavailableException("The style catalog is not available on this server.");
        var graphProvider = httpContext.RequestServices.GetService<IMetadataV2GraphProvider>()
            ?? throw new GeoprocessingStoreUnavailableException("The metadata catalog is not available on this server.");

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var layer = await MapToolLayerResolver.ResolveForReadAsync(
            httpContext, snapshot, argument.ServiceId, argument.ServiceLayerIndex, AuthorizationOperation.Admin, cancellationToken)
            .ConfigureAwait(false);

        var styleId = argument.StyleId!.Trim();
        var preset = await styleCatalog.GetStyleAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (preset is null)
        {
            var available = await styleCatalog.ListStylesAsync(cancellationToken).ConfigureAwait(false);
            var presetIds = available.Count == 0
                ? "(none available)"
                : string.Join(", ", available.Select(s => s.StyleId));
            throw new GeoprocessingValidationException(
                $"Unknown style preset '{styleId}'. Valid presets: {presetIds}. "
                + "List presets with honua_get_style (omit styleId).");
        }

        var request = new OperationRequest
        {
            OperationId = "style.apply-preset",
            DryRun = argument.DryRun,
            Parameters = new Dictionary<string, string?>
            {
                ["serviceId"] = layer.Service.Metadata.Id,
                ["serviceLayerIndex"] = argument.ServiceLayerIndex!.Value.ToString(CultureInfo.InvariantCulture),
                ["styleId"] = styleId,
            },
        };
        var policyContext = new OperationPolicyContext
        {
            PrincipalId = McpAuthorizationHelper.ResolveActorId(principal),
            AuthorizationOutcome = authorization.AuthorizationOutcome,
            TenantId = httpContext.RequestServices.GetService<ITenantContext>()?.TenantId,
            Tier = httpContext.RequestServices.GetService<ILicenseEntitlementService>()?
                .GetSnapshot().Edition.ToString().ToLowerInvariant(),
            SchemaName = httpContext.RequestServices.GetService<ISchemaContext>()?.CurrentSchema,
            Roles = principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value).ToArray(),
            ScopeGoverned = OperatorScopeCatalog.IsScopeGoverned(principal),
            RecognizedScopes = OperatorScopeCatalog.CollectRecognizedScopes(principal)
                .OrderBy(scope => scope, StringComparer.Ordinal).ToArray(),
        };
        OperationHandle operation;
        if (approval.IsRequired && !request.DryRun)
        {
            var proposer = invoker as IOperationProposalSubmitter
                ?? throw new GeoprocessingStoreUnavailableException("The style proposal runtime is not available on this server.");
            operation = await proposer.ProposeAsync(request, policyContext, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            operation = await invoker.SubmitAsync(request, policyContext, cancellationToken).ConfigureAwait(false);
        }
        if (ApprovalContinuation.TryRequest(httpContext, operation) is { } inputRequired)
        {
            return inputRequired;
        }
        if (operation.Status == OperationHandleStatus.RequiresApproval)
        {
            throw new GeoprocessingApprovalRequiredException(
                operation.ApprovalLane ?? operation.OperationId, operation.Reason, operation.ProposalId);
        }
        if (operation.Status == OperationHandleStatus.Denied)
        {
            throw new GeoprocessingAuthorizationException(requiresAuthentication: false);
        }
        if (operation.Status != OperationHandleStatus.Completed)
        {
            throw new GeoprocessingPreconditionFailedException(
                operation.Reason ?? "The style preset operation did not complete.");
        }

        return CompletedResult(operation, new(argument, layer.Service.Metadata.Id, preset));
    }

    private sealed record StyleCompletion(McpApplyStylePresetArgument Argument, string ServiceId, StyleCatalogRecord Preset);

    private static McpToolsCallResult CompletedResult(OperationHandle operation, StyleCompletion completion)
    {
        var (argument, serviceId, preset) = completion;
        var output = new McpApplyStylePresetOutput
        {
            Status = operation.Status.ToString(),
            OperationId = operation.OperationId,
            OperationInstanceId = operation.OperationInstanceId,
            HandleId = operation.HandleId,
            Durable = operation.EvidenceRefs.Contains(
                NonDurableDirectOperationInstanceStore.NonDurableEvidenceRef,
                StringComparer.Ordinal)
                ? false
                : null,
            CorrelationId = operation.CorrelationId,
            AuditId = operation.AuditId,
            CreatedAt = operation.CreatedAt,
            UpdatedAt = operation.UpdatedAt,
            AuthorizationOutcome = operation.AuthorizationOutcome,
            PolicyOutcome = operation.PolicyDecision?.ToString(),
            ServiceId = serviceId,
            ServiceLayerIndex = argument.ServiceLayerIndex!.Value,
            StyleId = preset.StyleId,
            Title = preset.Title,
            StyleVersion = preset.StyleVersion,
            Applied = !argument.DryRun,
            DryRun = argument.DryRun,
            Warning = (operation.Result?.Details?.ContainsKey("metadataReconciliationPending") ?? false)
                ? operation.Reason : null,
        };
        return McpToolHelpers.SuccessResult(output, MapToolJsonContext.Default.McpApplyStylePresetOutput);
    }
}
